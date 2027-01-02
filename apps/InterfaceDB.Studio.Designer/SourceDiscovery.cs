// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Xml;
using System.Xml.Linq;

namespace InterfaceDB.Tools.Designer.Analysis;

/// <summary>Walk the selected tree only. Read solution membership without loading MSBuild, imports, tasks or assemblies.</summary>
public sealed class SourceDiscovery : ISourceDiscovery
{
    private static readonly StringComparer Names = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "artifacts", "packages", "node_modules", "TestResults", "coverage", "wwwroot", "dist",
        "Binaries", "DerivedDataCache", "Intermediate", "Saved", "Library", "Logs", "Temp", "out", "publish"
    };
    private const int MaxSources = 12000, MaxDirectories = 25000, MaxBytes = 2 * 1024 * 1024;
    private const long MaxSourceBytes = 96L * 1024 * 1024;

    public SourceInventory Discover(string path, IProgress<ScanProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Choose a source folder, project or solution.");
        var entry = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim().Trim('"')));
        var isFolder = Directory.Exists(entry);
        var extension = Path.GetExtension(entry).ToLowerInvariant();
        if (!isFolder && (!File.Exists(entry) || extension is not (".sln" or ".slnx" or ".csproj")))
            throw new ArgumentException("Choose an existing folder, .csproj, .sln or .slnx file.");
        var root = isFolder ? entry : Path.GetDirectoryName(entry)!;
        if (Names.Equals(Path.GetPathRoot(root), root))
            throw new ArgumentException("Choose a project folder inside the drive.");
        if (IsLink(entry) || IsLink(root)) throw new ArgumentException("Select the physical folder instead of a link.");

        var notes = new List<ScanNote>();
        var localExclusions = isFolder ? ReadLocalRootExclusions(root) : null;
        var solutions = new List<SourceSolution>();
        var projects = new List<string>();
        var candidates = new List<(string Path, long Size)>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new(root));
        int visited = 0;
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            if (++visited > MaxDirectories) throw TooLarge();
            if (visited == 1 || visited % 50 == 0)
                progress?.Report(new("Finding C# files", candidates.Count, 0, Relative(directory.FullName)));
            try
            {
                foreach (var item in directory.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (item.Name.StartsWith('.') || (item.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (item is DirectoryInfo child)
                    {
                        if (Excluded.Contains(child.Name)) continue;
                        if (visited == 1 && localExclusions?.Contains(child.Name) == true)
                        {
                            notes.Add(new(child.Name, 0, "Skipped a folder listed in .git/info/exclude. Open it directly to scan it."));
                            continue;
                        }
                        pending.Push(child);
                        continue;
                    }
                    if (item is not FileInfo file) continue;
                    switch (file.Extension.ToLowerInvariant())
                    {
                        case ".csproj": projects.Add(Relative(file.FullName)); break;
                        case ".sln":
                        case ".slnx":
                            if (isFolder || Names.Equals(entry, file.FullName))
                                solutions.Add(ReadSolution(file, root, notes, token));
                            break;
                        case ".cs":
                            if (IsGenerated(file.Name)) break;
                            if (candidates.Count >= MaxSources * 3) throw TooLarge();
                            candidates.Add((Relative(file.FullName), file.Length));
                            break;
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                notes.Add(new(Relative(directory.FullName), 0, "Could not read the whole folder."));
            }
        }

        // Keep directory boundaries even for projects outside the selected solution. Otherwise
        // a nested test project would be silently assigned to its nearest included parent.
        projects.Sort(Names);
        var boundaries = projects.GroupBy(p => Path.GetDirectoryName(p)!, Names).ToArray();
        if (!isFolder)
        {
            if (extension == ".csproj") projects.RemoveAll(p => !Names.Equals(p, Relative(entry)));
            else
            {
                var members = solutions.SingleOrDefault()?.Projects;
                if (members is null || members.Length == 0)
                    throw new ArgumentException("No local C# projects in this solution. Try its containing folder.");
                projects.RemoveAll(p => !members.Contains(p, Names));
            }
            if (projects.Count == 0) throw new ArgumentException("The selected project files could not be found inside this folder.");
        }

        solutions = [.. solutions.OrderByDescending(s => Path.GetDirectoryName(s.File) == "")
            .ThenByDescending(s => s.Projects.Length).ThenBy(s => s.File, Names)];
        var selectedProjects = projects.ToHashSet(Names);
        var byDirectory = new Dictionary<string, string?>(Names);
        foreach (var group in boundaries)
        {
            var selected = group.Where(selectedProjects.Contains).ToArray();
            byDirectory.Add(group.Key, selected.FirstOrDefault());
            if (selected.Length > 1)
                notes.Add(new(selected[0], 0, "Multiple project files share this folder. Files are grouped under the first project. Open one project to narrow the scan."));
        }
        foreach (var solution in solutions)
        {
            var missing = solution.Projects.Count(p => !selectedProjects.Contains(p));
            if (missing > 0) notes.Add(new(solution.File, 0, $"{missing} project file(s) could not be found in the selected tree."));
        }
        var files = new List<SourceFile>();
        long total = 0;
        foreach (var candidate in candidates.OrderBy(x => x.Path, Names))
        {
            token.ThrowIfCancellationRequested();
            var dir = Path.GetDirectoryName(candidate.Path);
            string? project = null;
            while (dir != null && !byDirectory.TryGetValue(dir, out project))
                dir = dir.Length == 0 ? null : Path.GetDirectoryName(dir);
            if (!isFolder && project is null) continue;
            if (candidate.Size > MaxBytes)
            {
                notes.Add(new(candidate.Path, 0, "Skipped a source file larger than 2 MiB."));
                continue;
            }
            total += candidate.Size;
            if (total > MaxSourceBytes || files.Count >= MaxSources) throw TooLarge();
            files.Add(new(candidate.Path, project ?? ""));
        }
        return new(entry, root, [.. files], [.. projects], [.. solutions], notes);

        string Relative(string file) => Path.GetRelativePath(root, file);
    }

    public string? Read(SourceInventory inventory, SourceFile file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var path = Path.GetFullPath(file.Path, inventory.Root);
            if (!Within(inventory.Root, path) || IsLink(path)) throw new IOException();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxBytes) throw new IOException();
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd();
            if (text.AsSpan(0, Math.Min(512, text.Length)).Contains("<auto-generated", StringComparison.OrdinalIgnoreCase))
                return null;
            return text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            inventory.Notes.Add(new(file.Path, 0, "Could not read this file. Check access and rescan."));
            return null;
        }
    }

    private static SourceSolution ReadSolution(FileInfo file, string root, List<ScanNote> notes, CancellationToken token)
    {
        var name = Path.GetRelativePath(root, file.FullName);
        var members = new HashSet<string>(Names);
        try
        {
            if (file.Length > MaxBytes) throw new IOException();
            foreach (var path in ProjectEntries(file))
            {
                token.ThrowIfCancellationRequested();
                if (!path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) continue;
                var full = Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar), file.DirectoryName!);
                if (Within(root, full)) members.Add(Path.GetRelativePath(root, full));
                else notes.Add(new(name, 0, "Skipped a project outside the selected folder."));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        {
            notes.Add(new(name, 0, "Could not read the project list."));
        }
        return new(name, [.. members.Order(Names)]);
    }

    private static IEnumerable<string> ProjectEntries(FileInfo file)
    {
        if (file.Extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            using var reader = XmlReader.Create(file.FullName, new XmlReaderSettings
            { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxBytes });
            foreach (var project in XDocument.Load(reader).Descendants().Where(e => e.Name.LocalName == "Project"))
                if (project.Attribute("Path") is { } path) yield return path.Value;
        }
        else
        {
            foreach (var line in File.ReadLines(file.FullName))
                if (line.TrimStart().StartsWith("Project(", StringComparison.Ordinal) && line.Split('"') is { Length: >= 6 } parts)
                    yield return parts[5];
        }
    }

    private static bool IsGenerated(string name) =>
        name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase);

    // Only literal, anchored directories in this checkout. Never invoke Git or follow
    // a worktree pointer outside the selected folder. Ambiguous rules leave files visible.
    private static HashSet<string>? ReadLocalRootExclusions(string root)
    {
        try
        {
            var git = Path.Combine(root, ".git");
            var info = Path.Combine(git, "info");
            var exclude = Path.Combine(info, "exclude");
            if (!Directory.Exists(git) || IsLink(git) || !Directory.Exists(info) || IsLink(info)
                || !File.Exists(exclude) || IsLink(exclude)) return null;

            using var file = File.OpenRead(exclude);
            var length = file.Length;
            if (length > 64 * 1024) return null;
            var bytes = new byte[length];
            file.ReadExactly(bytes);
            using var rules = new StringReader(System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
            var names = new HashSet<string>(Names);
            while (rules.ReadLine() is { } rule)
            {
                if (rule.StartsWith('!')) return null;
                if (rule.Length < 3 || !rule.StartsWith('/') || !rule.EndsWith('/')) continue;
                var name = rule[1..^1];
                if (name.IndexOfAny(['/', '\\', '*', '?', '[', ']']) < 0) names.Add(name);
            }
            return names;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool Within(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    private static ArgumentException TooLarge() => new("This source tree is too large. Select a smaller folder or a specific solution.");
}
