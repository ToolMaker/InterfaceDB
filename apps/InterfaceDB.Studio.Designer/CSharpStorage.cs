// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Tools.Designer.Editing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace InterfaceDB.Tools.Designer.Analysis;

internal static class CSharpStorage
{
    public static DraftStorage Read(AttributeSyntax[] attributes)
    {
        var index = attributes.Find("NotSearchIndexed") != null ? "Exclude" :
            attributes.Find("SearchIndex") != null ? "Include" : "Inherit";
        var access = attributes.Find("StorageAccess");
        var encryption = attributes.Find("EncryptedStorage");
        var mode = Argument(access, 0, "mode")?.ToString().Split('.').Last() ?? "None";
        return new(index, mode, Text(Argument(access, 1, "membership")), encryption != null,
            Text(Argument(encryption, 0, "profileName")));
    }

    private static ExpressionSyntax? Argument(AttributeSyntax? marker, int index, string name)
    {
        var args = marker?.ArgumentList?.Arguments ?? default;
        return args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == name)?.Expression ??
            (args.Count > index && args[index].NameColon == null ? args[index].Expression : null);
    }

    private static string Text(ExpressionSyntax? expression) => expression switch
    {
        LiteralExpressionSyntax literal => literal.Token.ValueText,
        _ => expression?.ToString() ?? ""
    };

    // Change only settings the author actually touched. Preserve constant expressions, aliases,
    // custom marker arguments and the location of an existing marker on a partial declaration.
    public static CompilationUnitSyntax Apply(CompilationUnitSyntax root, DraftStorage previous, DraftStorage next)
    {
        if (previous.Index != next.Index)
        {
            var index = next.Index switch
            {
                "Inherit" => null,
                "Include" => "SearchIndex",
                "Exclude" => "NotSearchIndexed",
                _ => throw new ArgumentException("Choose a supported index policy.")
            };
            root = Change(root, index, "SearchIndex", "NotSearchIndexed");
        }
        if (previous.Access != next.Access || next.Access == "Membership" && previous.Membership != next.Membership)
        {
            var access = next.Access switch
            {
                "None" => null,
                "Shared" or "User" => $"StorageAccess(StorageAccessMode.{next.Access})",
                "Membership" when next.Membership.Length > 0 =>
                    $"StorageAccess(StorageAccessMode.Membership, {Literal(next.Membership).Text})",
                _ => throw new ArgumentException("Choose an access mode and enter a name for membership access.")
            };
            root = Change(root, access, "StorageAccess");
        }
        if (next.Encrypted != previous.Encrypted || next.Encrypted && next.Profile != previous.Profile)
        {
            var encrypted = !next.Encrypted ? null : next.Profile.Length == 0 ? "EncryptedStorage"
                : $"EncryptedStorage({Literal(next.Profile).Text})";
            root = Change(root, encrypted, "EncryptedStorage");
        }
        return root;
    }

    private static CompilationUnitSyntax Change(CompilationUnitSyntax root, string? text, params string[] names)
    {
        var declarations = root.DescendantNodes().OfType<InterfaceDeclarationSyntax>().ToArray();
        var original = declarations.SelectMany(CSharpSyntax.Attributes).FirstOrDefault(a =>
            names.Any(n => CSharpSyntax.Simple(a.Name) is var name && (name == n || name == n + "Attribute")));
        if (text != null)
        {
            var marker = CSharpDraftLanguage.Marker(text);
            if (original != null) return root.ReplaceNode(original, marker.Attributes[0].WithTriviaFrom(original));
            var first = declarations[0];
            var changed = first.WithoutLeadingTrivia().AddAttributeLists(marker).WithLeadingTrivia(first.GetLeadingTrivia());
            return root.ReplaceNode(first, changed);
        }
        if (original is null) return root;
        var list = (AttributeListSyntax)original.Parent!;
        return root.RemoveNode(list.Attributes.Count == 1 ? list : original, SyntaxRemoveOptions.KeepExteriorTrivia)!;
    }
}
