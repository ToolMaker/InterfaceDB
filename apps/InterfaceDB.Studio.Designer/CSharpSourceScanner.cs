// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Diagnostics;
using InterfaceDB.Tools.Designer.Architecture;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace InterfaceDB.Tools.Designer.Analysis;

public sealed class CSharpSourceScanner(ISourceDiscovery discovery) : ISourceScanner
{
    public Task<SourceDesign> ScanAsync(string path, IProgress<ScanProgress>? progress = null, CancellationToken token = default)
        => Task.Run(() => Scan(path, progress, token), token);

    private SourceDesign Scan(string path, IProgress<ScanProgress>? progress, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var inventory = discovery.Discover(path, progress, token);
        var trees = new List<SyntaxTree>();
        var projects = new Dictionary<SyntaxTree, string>();
        var declarations = new List<TypeDeclarationSyntax>();
        var namespaces = new HashSet<DeclaredNamespace>();
        var otherTypes = new List<ArchitectureType>();
        var uses = new List<GenericNameSyntax>();
        var options = new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.Parse)
            .WithFeatures([new("FileBasedProgram", "true")]);
        for (int i = 0; i < inventory.Files.Length; i++)
        {
            var file = inventory.Files[i];
            if (i % 20 == 0 || i == inventory.Files.Length - 1)
                progress?.Report(new("Reading declarations", i + 1, inventory.Files.Length, file.Path));
            if (discovery.Read(inventory, file, token) is not { } content) continue;
            var tree = CSharpSyntaxTree.ParseText(content, options, file.Path, cancellationToken: token);
            trees.Add(tree);
            projects[tree] = file.Project;
            var root = tree.GetRoot(token);
            if (root.ContainsDiagnostics)
                foreach (var error in tree.GetDiagnostics(token).Where(e => e.Severity == DiagnosticSeverity.Error).Take(3))
                    inventory.Notes.Add(new(file.Path, error.Location.GetLineSpan().StartLinePosition.Line + 1, error.GetMessage()));
            foreach (var node in root.DescendantNodes())
            {
                if (node is TypeDeclarationSyntax type && !type.Identifier.IsMissing) declarations.Add(type);
                if (node is BaseNamespaceDeclarationSyntax ns && !ns.Name.IsMissing)
                    namespaces.Add(new(CSharpSyntax.Namespace(ns), file.Project, file.Path));
                if (node is EnumDeclarationSyntax or DelegateDeclarationSyntax)
                    otherTypes.Add(Describe(node, file.Project));
                if (node is GenericNameSyntax generic && IsRepositoryUse(generic)) uses.Add(generic);
            }
        }

        progress?.Report(new("Linking interfaces", 0, 0, $"{declarations.Count:N0} type declarations"));
        // A source-only binding pass. The only metadata we use is the running framework's core library.
        // No project evaluation, package restore, external DLLs, analyzers, source generators or emit.
        var compilation = CSharpCompilation.Create("DesignerSource", trees,
            typeof(object).Assembly.Location is { Length: > 0 } core ? [MetadataReference.CreateFromFile(core)] : [],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, concurrentBuild: false));
        var index = new CSharpTypeIndex(compilation, projects, inventory.Notes, token);
        var interfaces = index.Build(declarations, uses, progress);
        var graph = index.Architecture(uses, progress);
        graph = graph with { Declarations = [.. namespaces], OtherTypes = [.. graph.OtherTypes, .. otherTypes] };
        return new(inventory.Entry, inventory.Root, "C#", trees.Count, inventory.Projects, inventory.Solutions,
            interfaces, [.. inventory.Notes], watch.Elapsed) { Architecture = graph };
    }

    private static ArchitectureType Describe(SyntaxNode node, string project)
    {
        var token = node is EnumDeclarationSyntax value ? value.Identifier : ((DelegateDeclarationSyntax)node).Identifier;
        var kind = node is EnumDeclarationSyntax ? "enum" : "delegate";
        var name = string.Join(".", node.Ancestors().OfType<TypeDeclarationSyntax>().Reverse()
            .Select(t => t.Identifier.Text).Append(token.Text));
        var id = $"{project}|<{kind}>|{node.SyntaxTree.FilePath}|{node.SpanStart}";
        return new(id, name, CSharpSyntax.Namespace(node), project, false,
            new(node.SyntaxTree.FilePath, CSharpSyntax.Line(node), $"{kind} {name}")) { Kind = kind };
    }

    private static bool IsRepositoryUse(GenericNameSyntax name)
    {
        var method = name.Identifier.ValueText;
        return method is "IRepository" or "IEnvelopeRepository" or "AddRelationship" ||
            method.StartsWith("Add", StringComparison.Ordinal) && method.Contains("Repository", StringComparison.Ordinal);
    }
}

internal sealed class CSharpTypeIndex(CSharpCompilation compilation, Dictionary<SyntaxTree, string> projects,
    List<ScanNote> notes, CancellationToken token) : ICSharpSymbols
{
    private sealed class Entry(string id, string name, string ns, string project)
    {
        public string Id => id;
        public string Name => name;
        public string Namespace => ns;
        public string Project => project;
        public List<TypeDeclarationSyntax> Parts { get; } = [];
        public List<(string Name, Entry? Entry, string Display)> Parents { get; } = [];
        public List<DesignUsage> Usages { get; } = [];
        public List<DesignLink> Links { get; } = [];
        public bool IsInterface => Parts[0] is InterfaceDeclarationSyntax;
        public AttributeSyntax[] Attributes => [.. Parts.SelectMany(CSharpSyntax.Attributes)];
    }

    private readonly Dictionary<string, Entry> _entries = [];
    private readonly Dictionary<(SyntaxTree Tree, int Position), Entry> _declarations = [];
    private readonly ConcurrentDictionary<SyntaxTree, SemanticModel> _models = new();

    public SemanticModel Model(SyntaxNode node) => _models.GetOrAdd(node.SyntaxTree,
        static (tree, source) => source.GetSemanticModel(tree, ignoreAccessibility: true), compilation);

    public DesignInterface[] Build(List<TypeDeclarationSyntax> declarations, List<GenericNameSyntax> uses,
        IProgress<ScanProgress>? progress)
    {
        foreach (var node in declarations)
        {
            token.ThrowIfCancellationRequested();
            var project = projects[node.SyntaxTree];
            var ns = CSharpSyntax.Namespace(node);
            var name = node.Identifier.ValueText;
            var nested = string.Join(".", node.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse()
                .Select(t => t.Identifier.ValueText + (t.Arity == 0 ? "" : $"`{t.Arity}")));
            var qualified = ns.Length == 0 ? nested : $"{ns}.{nested}";
            var id = $"{project}|{qualified}";
            if (node.Modifiers.Any(SyntaxKind.FileKeyword)) id += $"|{node.SyntaxTree.FilePath}";
            if (!_entries.TryGetValue(id, out var entry))
            {
                _entries.Add(id, entry = new(id, name, ns, project));
            }
            else if (node is InterfaceDeclarationSyntax && !node.Modifiers.Any(SyntaxKind.PartialKeyword))
                Note(node, "Duplicate declaration in this project. Review the source files.");
            entry.Parts.Add(node);
            _declarations.Add((node.SyntaxTree, node.SpanStart), entry);
        }

        foreach (var entry in _entries.Values)
        {
            token.ThrowIfCancellationRequested();
            foreach (var type in entry.Parts.SelectMany(p => p.BaseList?.Types.Select(b => b.Type) ?? []))
            {
                var parent = Resolve(type);
                var name = CSharpSyntax.Simple(type);
                if (name != "IStoredContract" && Model(type).GetTypeInfo(type, token).Type?.Name == "IStoredContract")
                    name = "IStoredContract";
                entry.Parents.Add((name, parent, type.ToString()));
            }
        }

        foreach (var entry in _entries.Values.Where(e => !e.IsInterface && e.Parents.Count != 0))
        {
            foreach (var ancestor in Ancestors(entry).Where(t => t.IsInterface))
                ancestor.Usages.Add(new("Implementation", entry.Name, CSharpSyntax.Header(entry.Parts[0])));
        }
        foreach (var usage in uses) AddUsage(usage);

        var entriesToRead = _entries.Values.Where(e => e.IsInterface).ToArray();
        var interfaces = new List<DesignInterface>();
        foreach (var entry in entriesToRead)
        {
            token.ThrowIfCancellationRequested();
            if (interfaces.Count % 20 == 0)
                progress?.Report(new("Inspecting interfaces", interfaces.Count + 1, entriesToRead.Length, entry.Name));
            interfaces.Add(Describe(entry));
        }

        // A link is found from a source declaration. Keep the reverse direction navigable as well.
        var reverse = interfaces.SelectMany(i => i.Links
            .Where(l => l.TargetId is not null && l.TargetId != i.Id)
            .Select(l => (l.TargetId, Link: new DesignLink(l.Label == "Extends" ? "Extended by" : "Referenced by",
                i.Name, i.Id, l.Detail, l.Source)))).ToLookup(x => x.TargetId, x => x.Link);
        return [.. interfaces.Select(i => i with { Links = [.. i.Links.Concat(reverse[i.Id]).Distinct()] })
            .OrderByDescending(i => i.Stored).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Namespace, StringComparer.Ordinal).ThenBy(i => i.Project, StringComparer.Ordinal)];
    }

    private void AddUsage(GenericNameSyntax usage)
    {
        token.ThrowIfCancellationRequested();
        var method = usage.Identifier.ValueText;
        var args = usage.TypeArgumentList.Arguments;
        if (args.Count == 0 || Resolve(args[0]) is not { IsInterface: true } entry) return;
        var site = CSharpSyntax.Site(usage);
        if (method == "AddRelationship" && args.Count >= 2)
        {
            var target = Resolve(args[1]);
            var call = usage.Ancestors().OfType<InvocationExpressionSyntax>().FirstOrDefault();
            var paths = call?.ArgumentList.Arguments.Select(a => a.Expression).OfType<LambdaExpressionSyntax>()
                .Select(l => l.Body.ToString()).Take(2) ?? [];
            entry.Links.Add(new("Registration", args[1].ToString(), target?.IsInterface == true ? target.Id : null,
                string.Join(" → ", paths), site));
        }
        else
        {
            var kind = method.StartsWith("Add", StringComparison.Ordinal) ? "Registration" : "Repository use";
            entry.Usages.Add(new(kind, method, site));
        }
    }

    public ArchitectureGraph Architecture(IEnumerable<GenericNameSyntax> repositories, IProgress<ScanProgress>? progress)
    {
        var declarations = _entries.Values.Select(e => new CSharpDeclaration(e.Id, e.Namespace, e.Project, e.Parts)).ToArray();
        return new CSharpArchitecture(this, token).Read(declarations, projects, repositories, progress);
    }

    public string? IdOf(TypeDeclarationSyntax declaration) =>
        _declarations.GetValueOrDefault((declaration.SyntaxTree, declaration.SpanStart))?.Id;

    public string? InterfaceId(INamedTypeSymbol? symbol, SyntaxTree origin) =>
        Resolve(symbol, origin) is { IsInterface: true } entry ? entry.Id : null;

    private Entry? Resolve(TypeSyntax type) => Resolve(Model(type).GetTypeInfo(type, token).Type as INamedTypeSymbol, type.SyntaxTree);

    private Entry? Resolve(INamedTypeSymbol? symbol, SyntaxTree origin)
    {
        if (symbol is null || symbol.TypeKind == TypeKind.Error) return null;
        // Distinct namespaces, arities and aliases may point to the very same file. Never guess a
        // link just because a type has a matching simple name somewhere in the selected folder.
        var matches = symbol.OriginalDefinition.DeclaringSyntaxReferences
            .Select(r => _declarations.GetValueOrDefault((r.SyntaxTree, r.Span.Start))).OfType<Entry>().Distinct().ToArray();
        if (matches.Length == 1) return matches[0];
        var local = matches.Where(m => m.Project == projects[origin]).Take(2).ToArray();
        return local.Length == 1 ? local[0] : null;
    }

    private static IEnumerable<Entry> Ancestors(Entry start)
    {
        var visited = new HashSet<Entry> { start };
        var pending = new Queue<Entry>();
        pending.Enqueue(start);
        while (pending.TryDequeue(out var next))
            foreach (var (_, parent, _) in next.Parents)
                if (parent is not null && visited.Add(parent))
                {
                    pending.Enqueue(parent);
                    yield return parent;
                }
    }

    private INamedTypeSymbol? ConstructedBase(Entry contract, Entry origin)
    {
        if (contract == origin || origin.Parts[0].Arity == 0) return null;
        var declaration = contract.Parts[0];
        var symbol = Model(declaration).GetDeclaredSymbol(declaration, token);
        return symbol?.AllInterfaces.FirstOrDefault(t => t.OriginalDefinition.DeclaringSyntaxReferences
            .Any(r => _declarations.GetValueOrDefault((r.SyntaxTree, r.Span.Start)) == origin));
    }

    private DesignInterface Describe(Entry entry)
    {
        var attrs = entry.Attributes;
        var ancestors = Ancestors(entry).Where(e => e.IsInterface && e.Name != "IStoredContract").ToArray();
        var scope = attrs.Find("StorageScope");
        var stored = scope != null || ancestors.Prepend(entry).Any(t => t.Parents.Any(p => p.Name == "IStoredContract"));
        var version = scope?.ArgumentList?.Arguments.FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == "VersionTag")?.Expression;
        var access = attrs.Find("StorageAccess") ?? ancestors.Select(a => a.Attributes.Find("StorageAccess")).FirstOrDefault(a => a != null);
        var links = entry.Links;
        var fields = new List<DesignField>();
        var other = new List<string>();
        foreach (var parent in entry.Parents.Where(p => p.Name != "IStoredContract"))
            links.Add(new("Extends", parent.Display, parent.Entry?.Id, "Base interface", null));

        foreach (var origin in ancestors.Prepend(entry))
        {
            var constructed = ConstructedBase(entry, origin);
            foreach (var member in origin.Parts.SelectMany(p => p.Members))
            {
                if (member is not PropertyDeclarationSyntax prop)
                {
                    if (member is MethodDeclarationSyntax method)
                        other.Add($"{method.ReturnType} {method.Identifier}{method.TypeParameterList}{method.ParameterList}");
                    else if (member is EventFieldDeclarationSyntax ev) other.Add($"event {ev.Declaration}");
                    else if (member is IndexerDeclarationSyntax ix) other.Add($"{ix.Type} this{ix.ParameterList}");
                    continue;
                }
                if (prop.Modifiers.Any(SyntaxKind.StaticKeyword) || prop.Modifiers.Any(SyntaxKind.PrivateKeyword)) continue;
                var attributes = CSharpSyntax.Attributes(prop).ToArray();
                var explicitIndex = attributes.Find("SearchIndex");
                var encryption = attributes.Find("EncryptedStorageField");
                var encrypted = encryption is not null;
                bool explicitConsent = explicitIndex is not null && encryption.Enabled("AllowSearchIndex");
                var claim = attributes.Find("StorageAccessClaim") is not null;
                var disabled = attributes.Find("NotSearchIndexed") is not null;
                if (encrypted && claim)
                    Note(prop, $"{entry.Name}.{prop.Identifier} cannot use encryption on an access claim.");
                else if (encrypted && explicitIndex != null && !explicitConsent)
                    Note(prop, $"{entry.Name}.{prop.Identifier} combines encryption and search without AllowSearchIndex = true.");
                else if (explicitConsent && !disabled)
                    Note(prop, $"{entry.Name}.{prop.Identifier} has a protected index. Searches expose data in authorized memory.");
                if (disabled && claim) Note(prop, $"{entry.Name}.{prop.Identifier} disables an access index.");
                var propertyType = constructed?.GetMembers(prop.Identifier.ValueText).OfType<IPropertySymbol>().FirstOrDefault()?.Type;
                var type = propertyType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? prop.Type.ToString();
                var readable = prop.ExpressionBody != null || prop.AccessorList?.Accessors.Any(a => a.IsKind(SyntaxKind.GetAccessorDeclaration)) == true;
                var index = readable && (!encrypted || explicitConsent && !claim) && !disabled &&
                    (origin == entry || claim || explicitIndex != null)
                    ? IndexMode(prop, explicitIndex, claim, attrs) : null;
                var field = new DesignField(prop.Identifier.ValueText, type, prop.AccessorList is { } accessors
                    ? string.Join(" ", accessors.Accessors.Select(a => a.Keyword.Text)) : "get",
                    origin.Name, attributes.Text(), index, encrypted, CSharpSyntax.Summary(prop), CSharpSyntax.Site(prop)) {
                        OwnerId = origin.Id,
                        Compressed = attributes.Find("CompressedStorageField") is not null,
                        CacheDecryptedString = encryption.Enabled("CacheDecryptedString")
                    };
                fields.Add(field);
                if (attributes.Find("StorageRelationship") is { } relationship)
                {
                    var args = relationship.ArgumentList?.Arguments ?? default;
                    var targetType = args.Select(a => a.Expression).OfType<TypeOfExpressionSyntax>().FirstOrDefault()?.Type ?? prop.Type;
                    var target = Resolve(targetType);
                    var targetKey = args.FirstOrDefault(a => a.NameEquals is null && a.Expression is not TypeOfExpressionSyntax)?.Expression;
                    var key = targetKey is InvocationExpressionSyntax invocation
                        ? invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression.ToString().Split('.').Last()
                        : targetKey?.ToString().Trim('"');
                    links.Add(new("Relationship", targetType.ToString(), target?.IsInterface == true ? target.Id : null,
                        $"{field.Name} → {key}", field.Source));
                    if (target == null) Note(prop, $"Relationship target {targetType} is outside this scan or ambiguous.");
                }
                else
                {
                    foreach (var reference in CSharpSyntax.ElementTypes(prop.Type))
                    {
                        if (Resolve(reference) is { } target && target != entry)
                        {
                            links.Add(new(target.IsInterface ? "Field type" : "Property type", target.Name, target.IsInterface ? target.Id : null,
                                field.Name, target.IsInterface ? CSharpSyntax.Site(target.Parts[0], includeCode: false) : CSharpSyntax.Shape(target.Parts[0])));
                        }
                        else if (Model(reference).GetTypeInfo(reference, token).Type is { TypeKind: TypeKind.Enum } enumeration &&
                            enumeration.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) is EnumDeclarationSyntax declaration)
                            links.Add(new("Enum", enumeration.Name, null, field.Name, CSharpSyntax.Site(declaration)));
                    }
                }
            }
        }

        return new(entry.Id, entry.Name, entry.Namespace, entry.Project, stored,
            version is null ? null : Constant(version),
            access?.ArgumentList?.Arguments.FirstOrDefault()?.Expression.ToString().Split('.').Last(),
            entry.Parts.Select(CSharpSyntax.Summary).FirstOrDefault(s => s != null), attrs.Text(),
            [.. entry.Parts.SelectMany(p => p.BaseList?.Types.Select(t => t.Type.ToString()) ?? []).Distinct()],
            [.. fields], [.. other], [.. entry.Parts.Select(p => CSharpSyntax.Site(p))],
            [.. entry.Usages.Distinct()], [.. links.Distinct()])
        {
            Imports = [.. entry.Parts.SelectMany(p => p.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().SelectMany(n => n.Usings)
                    .Concat(p.SyntaxTree.GetCompilationUnitRoot(token).Usings))
                .Select(u => u.ToString()).Distinct().OrderByDescending(u => u.StartsWith("global ", StringComparison.Ordinal))],
            Nested = entry.Parts[0].Ancestors().OfType<TypeDeclarationSyntax>().Any(),
            DisplayName = string.Join(".", entry.Parts[0].AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse()
                .Select(t => t.Identifier.Text + t.TypeParameterList?.ToString()))
        };
    }

    private string Constant(ExpressionSyntax expression)
    {
        var value = Model(expression).GetConstantValue(expression, token);
        return value is { HasValue: true, Value: string text } ? text : expression.ToString().Trim('"');
    }

    private string? IndexMode(PropertyDeclarationSyntax prop, AttributeSyntax? index, bool claim, AttributeSyntax[] attrs)
    {
        if (index is null && !claim && (attrs.Find("NotSearchIndexed") is not null || attrs.Find("SearchIndex") is null))
            return null;
        var mode = index?.ArgumentList?.Arguments.FirstOrDefault()?.Expression.ToString()
            .Replace("SearchIndexMode.", "", StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(mode) && mode != "Default")
            return claim && mode != "All" && !mode.Contains("Exact", StringComparison.Ordinal) ? $"Exact | {mode}" : mode;
        if (claim) return "Exact";
        var underlying = prop.Type is NullableTypeSyntax n ? n.ElementType : prop.Type;
        return CSharpSyntax.Simple(underlying) switch
        {
            "string" or "String" => "Exact | Prefix",
            "bool" or "Boolean" or "Guid" => "Exact",
            "int" or "uint" or "long" or "ulong" or "short" or "ushort" or "byte" or "sbyte" or "decimal"
                or "char" or "DateTime" or "DateTimeOffset" or "TimeSpan" or "Int32" or "Int64" or "Decimal" or "float" or "double" => "Exact | Range",
            _ when Model(underlying).GetTypeInfo(underlying, token).Type?.TypeKind == TypeKind.Enum => "Exact",
            _ => index is not null ? "Declared" : null
        };
    }

    private void Note(SyntaxNode node, string text) => notes.Add(new(node.SyntaxTree.FilePath, CSharpSyntax.Line(node), text));
}
