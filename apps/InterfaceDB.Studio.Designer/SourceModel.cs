// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Tools.Designer.Architecture;

namespace InterfaceDB.Tools.Designer.Analysis;

// These are source declarations, never host permissions or evidence of a deployed repository.
public sealed record CodeSite(string File, int Line, string Code)
{
    public string Label => $"{Path.GetFileName(File)} · {Line}";
    public string Documentation { get; init; } = "";
}

public sealed record ScanNote(string File, int Line, string Message);
public sealed record ScanProgress(string Phase, int Done, int Total, string Detail);
public sealed record SourceSolution(string File, string[] Projects);
public sealed record SourceFile(string Path, string Project);
public sealed record SourceInventory(string Entry, string Root, SourceFile[] Files, string[] Projects,
    SourceSolution[] Solutions, List<ScanNote> Notes);

public sealed record DesignField(string Name, string Type, string Accessors, string Owner, string[] Attributes,
    string? Index, bool Encrypted, string? Summary, CodeSite Source)
{
    public string? OwnerId { get; init; }
    public bool Compressed { get; init; }
    public bool CacheDecryptedString { get; init; }
}

public sealed record DesignLink(string Label, string TargetName, string? TargetId, string Detail, CodeSite? Source);
public sealed record DesignUsage(string Kind, string Name, CodeSite Source);

public sealed record DesignInterface(string Id, string Name, string Namespace, string Project, bool Stored,
    string? Version, string? Access, string? Summary, string[] Attributes, string[] Bases,
    DesignField[] Fields, string[] OtherMembers, CodeSite[] Parts, DesignUsage[] Usages, DesignLink[] Links)
{
    public string QualifiedName => Namespace.Length == 0 ? Name : $"{Namespace}.{Name}";
    public string ProjectName => Project.Length == 0 ? "Loose files" : Path.GetFileNameWithoutExtension(Project);
    public int Indexed => Fields.Count(f => f.Index is not null);
    public string[] Imports { get; init; } = [];
    public bool Nested { get; init; }
    public string DisplayName { get; init; } = Name;
}

public sealed record SourceDesign(string Entry, string Root, string Language, int FileCount, string[] Projects,
    SourceSolution[] Solutions, DesignInterface[] Interfaces, ScanNote[] Notes, TimeSpan Elapsed)
{
    public string Name => Path.GetFileName(Path.TrimEndingDirectorySeparator(Entry));
    public ArchitectureGraph Architecture { get; init; } = ArchitectureGraph.Empty;
}

public interface ISourceScanner
{
    Task<SourceDesign> ScanAsync(string path, IProgress<ScanProgress>? progress = null, CancellationToken token = default);
}

public interface ISourceDiscovery
{
    SourceInventory Discover(string path, IProgress<ScanProgress>? progress, CancellationToken token);
    string? Read(SourceInventory inventory, SourceFile file, CancellationToken token);
}

public interface IDesignerPlatform
{
    bool CanBrowse { get; }
    string? InitialPath { get; }
    bool StartInArchitecture => false;
    Task<string?> PickFolderAsync();
    Task<string?> PickProjectAsync();
    Task CopyAsync(string text);
    IReadOnlyList<string> Recent { get; }
    void Remember(string path);
    void Forget(string path);
}
