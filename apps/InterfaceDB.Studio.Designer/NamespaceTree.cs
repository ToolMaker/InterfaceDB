// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Tools.Designer.Architecture;

public sealed record NamespaceOrigin(string Folder, string ExampleFile);

/// <summary>A declaration is owned by one exact namespace. Intermediate segments
/// such as A.B in A.B.C exist for navigation even if no file declares A.B.</summary>
public sealed class NamespaceBranch
{
    internal NamespaceBranch(string path) => Path = path;
    public string Path { get; }
    public string FullName => Path.Length == 0 ? "Global namespace" : Path;
    public string Name => Path.Length == 0 ? FullName : Path[(Path.LastIndexOf('.') + 1)..];
    public string? Parent
    {
        get
        {
            var dot = Path.LastIndexOf('.');
            return dot < 0 ? null : Path[..dot];
        }
    }
    public NamespaceBranch[] Children { get; internal set; } = [];
    public ArchitectureType[] Direct { get; internal set; } = [];
    public int TypeCount { get; internal set; }
    public int InterfaceCount { get; internal set; }
    public NamespaceOrigin[] Origins { get; internal set; } = [];
    internal string[] Members { get; set; } = [];
    public bool HasContent => Direct.Length > 0 || Children.Length == 0;
}

public sealed class NamespaceTree
{
    private readonly Dictionary<string, NamespaceBranch> _byPath = new(StringComparer.Ordinal);
    public NamespaceBranch[] All { get; }
    public NamespaceBranch[] Roots { get; }
    public NamespaceBranch? Global => Find("");
    public int Count => All.Count(b => b.Path.Length != 0 && b.HasContent);
    public int TypeCount => Roots.Sum(r => r.TypeCount) + (Global?.TypeCount ?? 0);
    public NamespaceBranch? Find(string? path) => path == null ? null : _byPath.GetValueOrDefault(path);

    internal NamespaceTree(IEnumerable<ArchitectureType> types, IEnumerable<DeclaredNamespace> declarations)
    {
        var direct = types.ToLookup(t => t.Namespace, StringComparer.Ordinal);
        var declared = declarations.ToArray();
        foreach (var path in direct.Select(g => g.Key).Concat(declared.Select(n => n.Path)))
        {
            for (string? current = path; current != null && !_byPath.ContainsKey(current);)
            {
                var item = new NamespaceBranch(current);
                _byPath.Add(current, item);
                current = item.Parent;
            }
        }

        All = [.. _byPath.Values.OrderBy(n => n.Path.Length == 0)
            .ThenBy(n => n.Path, StringComparer.OrdinalIgnoreCase).ThenBy(n => n.Path, StringComparer.Ordinal)];
        var children = All.ToLookup(n => n.Parent);
        Roots = [.. children[null].Where(n => n.Path.Length != 0)];
        // Paths are relative to the selected folder. Show where a root came from even
        // when the declaration is empty, spans projects or lives in a loose file.
        var sources = declared.ToLookup(n => n.Path.Split('.', 2)[0], n => n.File, StringComparer.Ordinal);
        foreach (var root in Roots)
            root.Origins = [.. sources[root.Path].GroupBy(FirstFolder, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => new NamespaceOrigin(g.Key, g.Min(StringComparer.Ordinal)!))];
        foreach (var branch in All.OrderByDescending(n => n.Path.Length))
        {
            branch.Children = [.. children[branch.Path]];
            branch.Direct = [.. direct[branch.Path].OrderByDescending(t => t.IsInterface)
                .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Project, StringComparer.Ordinal)];
            branch.TypeCount = branch.Direct.Length + branch.Children.Sum(c => c.TypeCount);
            branch.InterfaceCount = branch.Direct.Count(t => t.IsInterface) + branch.Children.Sum(c => c.InterfaceCount);
            branch.Members = [.. branch.Children.SelectMany(c => c.Members)];
            if (branch.HasContent) branch.Members = [branch.Path, .. branch.Members];
        }
    }

    private static string FirstFolder(string file)
    {
        var separator = file.IndexOf(Path.DirectorySeparatorChar);
        return separator < 0 ? "" : file[..separator];
    }

    public IEnumerable<NamespaceBranch> Trail(string? path)
    {
        var steps = new Stack<NamespaceBranch>();
        for (var item = Find(path); item != null; item = Find(item.Parent)) steps.Push(item);
        return steps;
    }
}

public enum BranchCheck { Off, Mixed, On }
public sealed record NamespacePick(NamespaceBranch Branch, bool DirectOnly, string[] Members)
{
    public bool Partial => !DirectOnly && Members.Length < Branch.Members.Length;
}

/// <summary>Keep checked subtrees and their exceptions independent of the open namespace,
/// test project switch and solution filter. Use ordinal C# segments, never text prefixes.</summary>
internal sealed class NamespaceSelection
{
    private readonly Dictionary<string, bool> _subtrees = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _exact = new(StringComparer.Ordinal);
    public HashSet<string> Selected { get; } = new(StringComparer.Ordinal);

    public NamespaceSelection(NamespaceTree tree, NamespaceSelection? previous)
    {
        if (previous == null) return;
        foreach (var (key, value) in previous._subtrees)
            if (tree.Find(key) != null) _subtrees[key] = value;
        foreach (var (key, value) in previous._exact)
            if (tree.Find(key)?.HasContent == true) _exact[key] = value;
        Refresh(tree);
    }

    public void Clear()
    {
        _subtrees.Clear();
        _exact.Clear();
        Selected.Clear();
    }

    public BranchCheck Check(NamespaceBranch branch)
    {
        var count = branch.Members.Count(Selected.Contains);
        return count == 0 ? BranchCheck.Off : count == branch.Members.Length ? BranchCheck.On : BranchCheck.Mixed;
    }

    public void Set(NamespaceTree tree, NamespaceBranch branch, bool include, bool directOnly)
    {
        if (!directOnly)
        {
            bool IsInside(string path) => path == branch.Path || branch.Path.Length > 0 &&
                path.StartsWith(branch.Path + ".", StringComparison.Ordinal);
            foreach (var path in _subtrees.Keys.Where(IsInside).ToArray()) _subtrees.Remove(path);
            foreach (var path in _exact.Keys.Where(IsInside).ToArray()) _exact.Remove(path);
            if (Inherited(tree, branch) != include) _subtrees[branch.Path] = include;
        }
        else if (Inherited(tree, branch) == include) _exact.Remove(branch.Path);
        else _exact[branch.Path] = include;
        Refresh(tree);
    }

    public IEnumerable<NamespacePick> Picks(NamespaceTree tree)
    {
        // An exclusion does not create a new selection for every sibling. Keep the
        // branch that was actually checked, with its remaining exact namespaces.
        NamespaceBranch Owner(NamespaceBranch item)
        {
            if (_exact.ContainsKey(item.Path)) return item;
            for (var current = item; current != null; current = tree.Find(current.Parent))
                if (_subtrees.ContainsKey(current.Path)) return current;
            return item;
        }
        foreach (var group in tree.All.Where(i => Selected.Contains(i.Path)).GroupBy(Owner))
            yield return new(group.Key, _exact.GetValueOrDefault(group.Key.Path), [.. group.Select(b => b.Path)]);
    }

    private bool Inherited(NamespaceTree tree, NamespaceBranch branch)
    {
        for (var item = branch; item != null; item = tree.Find(item.Parent))
            if (_subtrees.TryGetValue(item.Path, out var included)) return included;
        return false;
    }

    private void Refresh(NamespaceTree tree)
    {
        Selected.Clear();
        foreach (var item in tree.All)
            if (item.HasContent && (_exact.TryGetValue(item.Path, out var value) ? value : Inherited(tree, item)))
                Selected.Add(item.Path);
        if (Selected.Count == 0) Clear();
    }
}
