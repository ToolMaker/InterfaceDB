// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Tools.Designer.Architecture;

internal static class RelationshipDisplay
{
    public static readonly RelationshipKind[] Kinds = Enum.GetValues<RelationshipKind>();
    public static string Label(this RelationshipKind kind) => kind switch
    {
        RelationshipKind.Injects => "Injection",
        RelationshipKind.Links => "Storage link",
        _ => kind.ToString()
    };

    public static string Explanation(this RelationshipKind kind) => kind switch
    {
        RelationshipKind.Extends => "An interface directly inherits another interface",
        RelationshipKind.Implements => "A class, struct or record directly declares an interface",
        RelationshipKind.Uses => "A field, event, property or method signature refers to an interface",
        RelationshipKind.Calls => "A method call binds to an interface member in the scanned code",
        RelationshipKind.Injects => "A constructor parameter or an injected property accepts an interface",
        RelationshipKind.Repository => "A type references or registers a repository for an interface",
        RelationshipKind.Links => "A storage attribute or registration links two interfaces",
        _ => ""
    };

    public static string Style(this MapArrow arrow) => arrow.SingleKind?.ToString() ?? "Mixed";
    public static string Summary(this MapArrow arrow) => string.Join(" · ", arrow.Connections
        .GroupBy(c => c.Kind).Select(g => $"{g.Key.Label()} × {g.Count()}"));
    public static string Caption(this MapNode node) => node.IsNamespace ? "Namespace" : node.IsProject ? "Project" : node.Type?.TopLevel == true ? "Top-level code" :
        node.Type?.IsInterface == true ? "Interface" : "Concrete type";
}
