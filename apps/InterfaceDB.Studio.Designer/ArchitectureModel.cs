// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Tools.Designer.Analysis;

namespace InterfaceDB.Tools.Designer.Architecture;

/// <summary>Each arrow points from the declaration or caller to the interface it references.</summary>
public enum RelationshipKind { Extends, Implements, Uses, Calls, Injects, Repository, Links }

public sealed record ArchitectureType(string Id, string Name, string Namespace, string Project,
    bool IsInterface, CodeSite Declaration)
{
    public string Kind { get; init; } = IsInterface ? "interface" : "class";
    public string FullName => Namespace.Length == 0 ? Name : $"{Namespace}.{Name}";
    public string ProjectName { get; init; } = Project.Length == 0 ? "Loose files" : Path.GetFileNameWithoutExtension(Project);
    public bool TopLevel { get; init; }
}

/// <summary>A call belongs to the concrete member. ContractId is present only for a uniquely
/// matched interface implementation. It permits an interface-level view without losing the caller.</summary>
public sealed record RelationshipSite(string Detail, CodeSite Source, string? ContractId = null, int Column = 1);

public sealed record ArchitectureEdge(string From, string To, RelationshipKind Kind, RelationshipSite[] Sites);
public sealed record DeclaredNamespace(string Path, string Project, string File);
public sealed record ArchitectureGraph(ArchitectureType[] Types, ArchitectureEdge[] Edges)
{
    // The ordinary maps keep their interface-centric inventory. The explorer can also
    // show a namespace with no interface usage and declarations with no links.
    public ArchitectureType[] OtherTypes { get; init; } = [];
    public DeclaredNamespace[] Declarations { get; init; } = [];
    public bool HasContent => Types.Length != 0 || OtherTypes.Length != 0 || Declarations.Length != 0;
    public static ArchitectureGraph Empty { get; } = new([], []);
}
