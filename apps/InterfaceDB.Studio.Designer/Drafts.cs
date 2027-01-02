// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Tools.Designer.Analysis;

namespace InterfaceDB.Tools.Designer.Editing;

public sealed record DraftField(string Name, string Type, string Search, bool Encrypted, string? Target = null, string? TargetKey = null)
{
    public bool Compressed { get; init; }
    public bool AllowSearchIndex { get; init; }
    public bool CacheDecryptedString { get; init; }
}
public sealed record DraftStorage(string Index = "Inherit", string Access = "None", string Membership = "",
    bool Encrypted = false, string Profile = "");
public sealed record DraftInfo(string Name, string Namespace, string Version, DraftField[] Fields, string[] Errors)
{
    public string FileName => Name.TrimStart('@') + ".cs";
    public DraftStorage Storage { get; init; } = new();
}

public interface IDraftLanguage
{
    string New(string? ns);
    string From(DesignInterface contract);
    DraftInfo Inspect(string source);
    string Header(string source, string name, string ns, string version, DraftStorage? storage = null);
    string SetField(string source, int index, DraftField value);
    string MoveOrDelete(string source, int index, int? target);
}

public interface IDraftWriter
{
    Task<string> SaveNewAsync(string directory, string source, CancellationToken token = default);
}

/// <summary>Saving is explicit and create-only. No scan or draft edit writes the source tree.</summary>
public sealed class DraftWriter(IDraftLanguage language) : IDraftWriter
{
    public async Task<string> SaveNewAsync(string directory, string source, CancellationToken token = default)
    {
        var info = language.Inspect(source);
        if (info.Errors.Length > 0) throw new ArgumentException(info.Errors[0]);
        var folder = new DirectoryInfo(directory);
        if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new ArgumentException("Choose a physical destination folder.");
        var name = info.FileName;
        if (Path.GetFileName(name) != name || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Choose an interface name that can be used as a file name.");
        var target = Path.Combine(folder.FullName, name);
        token.ThrowIfCancellationRequested();
        await using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 4096, FileOptions.Asynchronous);
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(source);
        return target;
    }
}
