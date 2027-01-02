// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace InterfaceDB.Tools.Designer.Analysis;

internal static class CSharpSyntax
{
    public static string Namespace(SyntaxNode node) => string.Join(".", node.AncestorsAndSelf()
        .OfType<BaseNamespaceDeclarationSyntax>().Reverse().SelectMany(n => n.Name.DescendantTokens())
        .Where(t => t.IsKind(SyntaxKind.IdentifierToken) && !t.IsMissing)
        .Select(t => SyntaxFacts.GetKeywordKind(t.ValueText) == SyntaxKind.None ? t.ValueText : "@" + t.ValueText));

    internal static bool Enabled(this AttributeSyntax? attribute, string name)
        => attribute?.ArgumentList?.Arguments.Any(a => a.NameEquals?.Name.Identifier.ValueText == name &&
            a.Expression.IsKind(SyntaxKind.TrueLiteralExpression)) == true;

    public static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    public static CodeSite Site(SyntaxNode node, bool includeCode = true)
    {
        var code = includeCode ? node.ToString() : "";
        var docs = node is InterfaceDeclarationSyntax ? string.Join("\n", node.GetLeadingTrivia()
            .Where(t => t.GetStructure() is DocumentationCommentTriviaSyntax).Select(t => t.ToFullString().TrimEnd())) : "";
        return new(node.SyntaxTree.FilePath, Line(node), code) { Documentation = docs };
    }

    public static CodeSite Header(TypeDeclarationSyntax type)
    {
        var line = type.Keyword.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        var parameters = type is RecordDeclarationSyntax record ? record.ParameterList : null;
        var signature = $"{type.Keyword} {type.Identifier}{type.TypeParameterList}{parameters} {type.BaseList}".Trim();
        return new(type.SyntaxTree.FilePath, line, signature);
    }

    public static CodeSite Shape(TypeDeclarationSyntax type)
    {
        var header = Header(type);
        var fields = type.Members.OfType<PropertyDeclarationSyntax>()
            .Where(p => p.Modifiers.Any(t => t.ValueText == "public") && !p.Modifiers.Any(t => t.ValueText == "static"))
            .Select(p => $"{p.Type} {p.Identifier}").ToArray();
        return fields.Length == 0 ? header : header with { Code = header.Code + "\n\n" + string.Join("\n", fields) };
    }

    public static string Simple(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax q => q.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
        SimpleNameSyntax n => n.Identifier.ValueText,
        NullableTypeSyntax nullable => Simple(nullable.ElementType),
        _ => type.ToString()
    };

    public static IEnumerable<TypeSyntax> ElementTypes(TypeSyntax type) => type switch
    {
        NullableTypeSyntax n => ElementTypes(n.ElementType),
        ArrayTypeSyntax a => ElementTypes(a.ElementType),
        QualifiedNameSyntax { Right: GenericNameSyntax g } => g.TypeArgumentList.Arguments.SelectMany(ElementTypes).Prepend(type),
        GenericNameSyntax g => g.TypeArgumentList.Arguments.SelectMany(ElementTypes).Prepend(g),
        TupleTypeSyntax t => t.Elements.SelectMany(e => ElementTypes(e.Type)),
        _ => [type]
    };

    public static IEnumerable<AttributeSyntax> Attributes(MemberDeclarationSyntax member)
        => member.AttributeLists.SelectMany(list => list.Attributes);

    public static AttributeSyntax? Find(this IEnumerable<AttributeSyntax> attributes, string name)
        => attributes.FirstOrDefault(a => Simple(a.Name) == name || Simple(a.Name) == name + "Attribute");

    public static string[] Text(this IEnumerable<AttributeSyntax> attributes)
        => [.. attributes.Select(a => a.ToString())];

    public static string? Summary(MemberDeclarationSyntax member)
    {
        var summary = member.GetLeadingTrivia().Select(t => t.GetStructure()).OfType<DocumentationCommentTriviaSyntax>()
            .SelectMany(c => c.Content.OfType<XmlElementSyntax>())
            .FirstOrDefault(e => e.StartTag.Name.LocalName.ValueText == "summary");
        if (summary is null) return null;
        var content = string.Concat(summary.Content.SelectMany(n => n.DescendantTokens()).Select(t => t.ValueText));
        return string.Join(' ', content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
