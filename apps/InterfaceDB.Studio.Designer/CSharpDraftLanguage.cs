// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Tools.Designer.Analysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace InterfaceDB.Tools.Designer.Editing;

/// <summary>Structured edits preserve the original declaration, unrecognised attributes and unrelated members.</summary>
public sealed class CSharpDraftLanguage : IDraftLanguage
{
    private static readonly string[] FrameworkImports = ["using System;", "using System.Collections.Generic;"];
    private static readonly string[] Imports = [.. FrameworkImports, "using InterfaceDB.Contracts;"];
    private static readonly string[] LegacyImports =
    [
        .. FrameworkImports, "using Idb.Libraries.Abstractions.Attributes;",
        "using Idb.Libraries.Abstractions.Dtos;", "using Idb.Libraries.Abstractions.Enums;"
    ];

    private static string[] StorageImports(IEnumerable<string> imports) =>
        imports.Any(text => text.StartsWith("using Idb.Libraries.Abstractions.", StringComparison.Ordinal))
            ? LegacyImports : Imports;

    public string New(string? ns) => string.Join("\n", Imports) + "\n\n" + $$"""
        namespace {{(string.IsNullOrWhiteSpace(ns) ? "MyApp.Contracts" : ns)}};

        [StorageScope(VersionTag = "1.0.0")]
        public interface IRecord : IStoredContract<IRecord>
        {
            [SearchIndex(SearchIndexMode.Exact)]
            Guid Id { get; set; }
        }
        """ + "\n";

    public string From(DesignInterface contract)
    {
        var imports = string.Join("\n", contract.Imports.Concat(contract.Stored ? StorageImports(contract.Imports) : []).Distinct());
        var ns = contract.Namespace.Length > 0 ? $"namespace {contract.Namespace};\n\n" : "";
        var parts = string.Join("\n\n", contract.Parts.Select(p => p.Documentation.Length == 0 ? p.Code : p.Documentation + "\n" + p.Code));
        return $"{imports}\n\n{ns}{parts}\n";
    }

    public DraftInfo Inspect(string source)
    {
        var root = ParseCompilationUnit(source);
        var errors = root.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)
            .Take(6).Select(d => $"Line {d.Location.GetLineSpan().StartLinePosition.Line + 1} · {d.GetMessage()}").ToList();
        var types = root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().ToArray();
        var declarations = types.OfType<InterfaceDeclarationSyntax>().ToArray();
        if (declarations.Length == 0) return new("", "", "", [], [.. errors, "Declare a C# interface."]);
        var first = declarations[0];
        var name = first.Identifier.Text;
        var ns = NamespaceOf(first);
        if (types.Length != declarations.Length || declarations.Skip(1).Any(d => d.Identifier.Text != name ||
            d.Arity != first.Arity || NamespaceOf(d) != ns ||
            !d.Modifiers.Any(SyntaxKind.PartialKeyword) || !first.Modifiers.Any(SyntaxKind.PartialKeyword)) ||
            root.DescendantNodes().Any(n => n is DelegateDeclarationSyntax or GlobalStatementSyntax))
            errors.Add("Use a single interface or its partial declarations in this draft.");
        var attributes = declarations.SelectMany(CSharpSyntax.Attributes).ToArray();
        var scope = attributes.Find("StorageScope");
        var storage = CSharpStorage.Read(attributes);
        if (storage.Access == "Membership" && string.IsNullOrWhiteSpace(storage.Membership))
            errors.Add("Choose a membership name for membership access.");
        if (attributes.Find("SearchIndex") != null && attributes.Find("NotSearchIndexed") != null)
            errors.Add("Choose either SearchIndex or NotSearchIndexed for the interface.");
        var version = scope?.ArgumentList?.Arguments.FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == "VersionTag")
            ?.Expression.ToString().Trim('"') ?? "";
        var properties = Properties(root);
        var fields = properties.Select(ReadField).ToArray();
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < fields.Length; i++)
        {
            var field = fields[i];
            var attrs = CSharpSyntax.Attributes(properties[i]).ToArray();
            var isString = field.Type.TrimEnd('?') is "string" or "String" or "System.String" or "global::System.String";
            if (!names.Add(field.Name.TrimStart('@'))) errors.Add($"Duplicate property {field.Name}.");
            if (field.Name.TrimStart('@') == first.Identifier.ValueText) errors.Add("A property cannot have the interface name.");
            if (attrs.Find("StorageAccessClaim") != null && (!isString || field.Encrypted || field.Search == "Exclude"))
                errors.Add($"{field.Name} needs a searchable, unencrypted string for an access claim.");
            if (field.Encrypted && attrs.Find("SearchIndex") != null && !field.AllowSearchIndex)
                errors.Add($"{field.Name} needs AllowSearchIndex = true to search an encrypted property.");
            if ((field.Compressed || field.CacheDecryptedString) && !isString)
                errors.Add($"{field.Name} needs a string type for compression or decrypted string caching.");
            if (field.Search == "Exclude" && attrs.Find("SearchIndex") != null)
                errors.Add($"{field.Name} has conflicting search annotations.");
            if (field.Search.Split('|', StringSplitOptions.TrimEntries).Any(f => f is "Contains" or "Prefix" or "Suffix" or "FullText" or "Vector") &&
                !isString)
                errors.Add($"{field.Name} needs a string type for this search mode.");
        }
        return new(name, ns, version, fields, [.. errors.Distinct().Take(8)]) { Storage = storage };
    }

    public string Header(string source, string name, string ns, string version, DraftStorage? storage = null)
    {
        RequireIdentifier(name, "interface");
        if (ns.Length > 0) foreach (var part in ns.Split('.')) RequireIdentifier(part, "namespace");
        var root = ParseCompilationUnit(source);
        var info = Inspect(source);
        if (info.Name.Length == 0) throw new ArgumentException("Declare an interface before changing its name.");
        if (name != info.Name) root = RenameInterface(root, name);
        var declarations = root.DescendantNodes().OfType<InterfaceDeclarationSyntax>().ToArray();
        var scopeOwner = declarations.FirstOrDefault(d => CSharpSyntax.Attributes(d).Find("StorageScope") != null) ?? declarations[0];
        root = root.ReplaceNodes(declarations, (original, current) =>
        {
            var updated = current;
            if (version != info.Version && original == scopeOwner)
            {
                var marker = CSharpSyntax.Attributes(updated).Find("StorageScope");
                if (marker is null)
                    updated = updated.AddAttributeLists(Marker($"StorageScope(VersionTag = {Literal(version).Text})"));
                else
                {
                    var args = marker.ArgumentList?.Arguments ?? default;
                    var previous = args.FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == "VersionTag");
                    if (previous != null) args = args.Remove(previous);
                    if (version.Length > 0)
                        args = args.Add(AttributeArgument(LiteralExpression(SyntaxKind.StringLiteralExpression, Literal(version)))
                            .WithNameEquals(NameEquals("VersionTag")));
                    updated = updated.ReplaceNode(marker, marker.WithArgumentList(AttributeArgumentList(args)));
                }
            }
            return updated;
        });
        if (ns != info.Namespace)
        {
            var spaces = root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().ToArray();
            if (spaces.Length > 1) throw new ArgumentException("Use Edit C# to change nested namespaces.");
            if (spaces.Length == 0)
                root = root.WithMembers(SingletonList<MemberDeclarationSyntax>(FileScopedNamespaceDeclaration(ParseName(ns)).WithMembers(root.Members)));
            else if (ns.Length == 0)
                root = root.AddUsings([.. spaces[0].Usings]).WithMembers(spaces[0].Members);
            else root = root.ReplaceNode(spaces[0].Name, ParseName(ns));
        }
        if (storage != null) root = CSharpStorage.Apply(root, info.Storage, storage);
        if (version != info.Version && version.Length > 0 || storage != null && info.Storage != storage)
            root = EnsureImports(root);
        return Format(root);
    }

    private static string NamespaceOf(InterfaceDeclarationSyntax node) =>
        string.Join(".", node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString()));

    private static CompilationUnitSyntax EnsureImports(CompilationUnitSyntax root, bool includeStorage = true)
    {
        var existing = root.Usings.Select(u => u.ToString()).ToArray();
        var missing = (includeStorage ? StorageImports(existing) : FrameworkImports).Except(existing);
        return root.AddUsings([.. missing.Select(text => ParseCompilationUnit(text).Usings.Single())]);
    }

    private static CompilationUnitSyntax RenameInterface(CompilationUnitSyntax root, string name)
    {
        // Bind the draft alone so a rename follows self-references without rewriting strings,
        // comments, identically named members, or similarly named types from another namespace.
        var tree = root.SyntaxTree;
        var model = CSharpCompilation.Create("Draft", [tree]).GetSemanticModel(tree);
        var declarations = root.DescendantNodes().OfType<InterfaceDeclarationSyntax>().ToArray();
        var symbol = model.GetDeclaredSymbol(declarations[0]);
        var references = root.DescendantNodes().OfType<SimpleNameSyntax>()
            .Where(n => n.Identifier.ValueText == symbol?.Name &&
                SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(n).Symbol?.OriginalDefinition, symbol))
            .Select(n => n.Identifier);
        var identifiers = declarations.Select(d => d.Identifier).Concat(references).ToArray();
        return root.ReplaceTokens(identifiers, (_, current) => ParseToken(name).WithTriviaFrom(current));
    }

    public string SetField(string source, int index, DraftField value)
    {
        RequireIdentifier(value.Name, "property");
        var type = ParseTypeName(value.Type);
        if (type.ContainsDiagnostics || type is PredefinedTypeSyntax p && p.Keyword.IsKind(SyntaxKind.VoidKeyword)
            || type.DescendantTrivia().Any(t => t.IsDirective || !t.IsKind(SyntaxKind.WhitespaceTrivia)))
            throw new ArgumentException("Enter a C# property type such as string, Guid? or List<int>.");
        var root = ParseCompilationUnit(source);
        var properties = Properties(root);
        var previous = index < 0 ? null : properties[index];
        var original = previous is null ? null : ReadField(previous);
        var updated = previous is null
            ? (PropertyDeclarationSyntax)ParseMemberDeclaration($"{value.Type} {value.Name} {{ get; set; }}")!
            : previous.WithIdentifier(ParseToken(value.Name).WithTriviaFrom(previous.Identifier)).WithType(type.WithTriviaFrom(previous.Type));
        if (original?.Search != value.Search)
        {
            var marker = value.Search switch
            {
                "Inherit" => null,
                "Exclude" => "NotSearchIndexed",
                "Default" => "SearchIndex",
                _ => $"SearchIndex({string.Join(" | ", value.Search.Split('|', StringSplitOptions.TrimEntries).Select(m => $"SearchIndexMode.{m}"))})"
            };
            updated = SetMarker(updated, marker, "SearchIndex", "NotSearchIndexed");
        }
        if (original?.Encrypted != value.Encrypted)
            updated = SetMarker(updated, value.Encrypted ? "EncryptedStorageField" : null, "EncryptedStorageField");
        if (value.Encrypted)
        {
            if (value.AllowSearchIndex != (original?.AllowSearchIndex ?? false))
                updated = SetEncryptionFlag(updated, "AllowSearchIndex", value.AllowSearchIndex);
            if (value.CacheDecryptedString != (original?.CacheDecryptedString ?? false))
                updated = SetEncryptionFlag(updated, "CacheDecryptedString", value.CacheDecryptedString);
        }
        if (value.Compressed != (original?.Compressed ?? false))
            updated = SetMarker(updated, value.Compressed ? "CompressedStorageField" : null, "CompressedStorageField");
        if (value.Target != original?.Target || value.TargetKey != original?.TargetKey)
        {
            if (value.Target != null)
            {
                if (value.Target.Length == 0 || ParseName(value.Target).ContainsDiagnostics) throw new ArgumentException("Choose a target interface.");
                RequireIdentifier(value.TargetKey ?? "", "target property");
            }
            updated = SetMarker(updated, value.Target is null ? null :
                $"StorageRelationship(typeof({value.Target}), nameof({value.Target}.{value.TargetKey}))", "StorageRelationship");
        }
        if (previous != null) root = root.ReplaceNode(previous, updated);
        else
        {
            var parent = root.DescendantNodes().OfType<InterfaceDeclarationSyntax>().First();
            root = root.ReplaceNode(parent, parent.AddMembers(updated));
        }
        var needsStorage = value.Search != "Inherit" || value.Encrypted || value.Compressed || value.Target != null;
        if (needsStorage || original?.Type != value.Type)
            root = EnsureImports(root, needsStorage);
        return Format(root);
    }

    public string MoveOrDelete(string source, int index, int? target)
    {
        var root = ParseCompilationUnit(source);
        var props = Properties(root);
        var before = props[index];
        if (target is null) return Format(root.RemoveNode(before, SyntaxRemoveOptions.KeepNoTrivia)!);
        var after = props[target.Value];
        return Format(root.ReplaceNodes([before, after], (node, _) => node == before ? after : before));
    }

    private static PropertyDeclarationSyntax[] Properties(CompilationUnitSyntax root)
        => [.. root.DescendantNodes().OfType<InterfaceDeclarationSyntax>().SelectMany(i => i.Members.OfType<PropertyDeclarationSyntax>())];

    private static DraftField ReadField(PropertyDeclarationSyntax property)
    {
        var attrs = CSharpSyntax.Attributes(property).ToArray();
        var index = attrs.Find("SearchIndex");
        var mode = attrs.Find("NotSearchIndexed") != null ? "Exclude" : index is null ? "Inherit" :
            index.ArgumentList?.Arguments.FirstOrDefault()?.Expression.ToString().Replace("SearchIndexMode.", "", StringComparison.Ordinal)
            ?? "Default";
        var relationship = attrs.Find("StorageRelationship");
        var args = relationship?.ArgumentList?.Arguments ?? default;
        var target = args.Select(a => a.Expression).OfType<TypeOfExpressionSyntax>().FirstOrDefault()?.Type.ToString()
            ?? (relationship is null ? null : property.Type.ToString().TrimEnd('?'));
        var key = args.FirstOrDefault(a => a.NameEquals is null && a.Expression is not TypeOfExpressionSyntax)?.Expression;
        return new(property.Identifier.Text, property.Type.ToString(), mode, attrs.Find("EncryptedStorageField") != null, target,
            key is InvocationExpressionSyntax invocation
                ? invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression.ToString().Split('.').Last()
                : key?.ToString().Trim('"'))
        {
            Compressed = attrs.Find("CompressedStorageField") != null,
            AllowSearchIndex = attrs.Find("EncryptedStorageField").Enabled("AllowSearchIndex"),
            CacheDecryptedString = attrs.Find("EncryptedStorageField").Enabled("CacheDecryptedString")
        };
    }

    private static PropertyDeclarationSyntax SetEncryptionFlag(PropertyDeclarationSyntax property, string name, bool enabled)
    {
        var marker = CSharpSyntax.Attributes(property).Find("EncryptedStorageField")!;
        var args = marker.ArgumentList?.Arguments ?? default;
        if (args.FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == name) is { } old)
            args = args.Remove(old);
        if (enabled) args = args.Add(AttributeArgument(LiteralExpression(SyntaxKind.TrueLiteralExpression))
            .WithNameEquals(NameEquals(IdentifierName(name))));
        return property.ReplaceNode(marker, marker.WithArgumentList(args.Count == 0 ? null : AttributeArgumentList(args)));
    }

    private static PropertyDeclarationSyntax SetMarker(PropertyDeclarationSyntax property, string? marker, params string[] names)
    {
        var lists = property.AttributeLists.Select(list =>
            list.WithAttributes(SeparatedList(list.Attributes.Where(a => !names.Any(n => CSharpSyntax.Simple(a.Name) is var name
                && (name == n || name == n + "Attribute")))))).Where(l => l.Attributes.Count > 0);
        var updated = property.WithoutLeadingTrivia().WithAttributeLists(List(lists));
        if (marker != null) updated = updated.AddAttributeLists(Marker(marker));
        return updated.WithLeadingTrivia(property.GetLeadingTrivia());
    }

    internal static AttributeListSyntax Marker(string text) =>
        ((PropertyDeclarationSyntax)ParseMemberDeclaration($"[{text}] string Value {{ get; }}")!).AttributeLists[0];

    private static void RequireIdentifier(string value, string kind)
    {
        var identifier = ParseToken(value);
        if (!identifier.IsKind(SyntaxKind.IdentifierToken) || identifier.ContainsDiagnostics || identifier.Text != value)
            throw new ArgumentException($"Enter a valid C# {kind} name.");
    }

    private static string Format(CompilationUnitSyntax root) => root.NormalizeWhitespace(eol: "\n").ToFullString() + "\n";
}
