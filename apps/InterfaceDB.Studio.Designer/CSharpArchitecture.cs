// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Tools.Designer.Architecture;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace InterfaceDB.Tools.Designer.Analysis;

internal interface ICSharpSymbols
{
    SemanticModel Model(SyntaxNode node);
    string? IdOf(TypeDeclarationSyntax declaration);
    string? InterfaceId(INamedTypeSymbol? symbol, SyntaxTree origin);
}

internal sealed record CSharpDeclaration(string Id, string Namespace, string Project, List<TypeDeclarationSyntax> Parts)
{
    public bool IsInterface => Parts[0] is InterfaceDeclarationSyntax;

    public ArchitectureType ToType()
    {
        var first = Parts[0];
        var name = string.Join(".", first.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse()
            .Select(t => t.Identifier.Text + t.TypeParameterList?.ToString()));
        return new(Id, name, Namespace, Project, IsInterface, CSharpSyntax.Header(first)) { Kind = first.Keyword.ValueText };
    }
}

/// <summary>Build a source graph using the same symbol identities as the interface designer.
/// Never attribute a call by method name or by matching a class name to an interface name.</summary>
internal sealed class CSharpArchitecture(ICSharpSymbols symbols, CancellationToken token)
{
    private readonly Dictionary<(string From, string To, RelationshipKind Kind), HashSet<RelationshipSite>> _edges = [];
    private readonly HashSet<string> _participants = [];
    private readonly HashSet<string> _methods = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ISymbol, string?> _implemented = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<SyntaxTree, ArchitectureType> _programs = [];

    public ArchitectureGraph Read(CSharpDeclaration[] declarations, IReadOnlyDictionary<SyntaxTree, string> projects,
        IEnumerable<GenericNameSyntax> repositories, IProgress<ScanProgress>? progress)
    {
        var declarationsHaveInterfaces = declarations.Any(d => d.IsInterface);
        foreach (var contract in declarations.Where(d => d.IsInterface))
            foreach (var method in contract.Parts.SelectMany(p => p.Members).OfType<MethodDeclarationSyntax>())
                _methods.Add(method.Identifier.ValueText);

        // Roslyn trees and semantic models can be queried concurrently. Limit concurrency to
        // keep the UI responsive and merge only the compact source evidence under the lock.
        var completed = 0;
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, OperatingSystem.IsWindows() ? 6 : 3),
            CancellationToken = token
        };
        progress?.Report(new("Tracing relationships", 0, declarations.Length, ""));
        Parallel.ForEach(declarations, options, owner =>
        {
            foreach (var part in owner.Parts)
            {
                if (declarationsHaveInterfaces) ReadDeclaration(owner, part);
                if (_methods.Count == 0) continue;
                // Nested declarations get their own pass and identity.
                foreach (var call in part.DescendantNodes(n => n == part || n is not TypeDeclarationSyntax)
                             .OfType<InvocationExpressionSyntax>())
                    ReadCall(owner.Id, owner.Parts[0].Identifier.Text, owner.IsInterface, call);
            }
            var done = Interlocked.Increment(ref completed);
            if (done % 24 == 0 || done == declarations.Length)
                progress?.Report(new("Tracing relationships", done, declarations.Length, owner.Parts[0].Identifier.ValueText));
        });

        // Entry points in modern C# projects frequently register and call services outside any named type.
        foreach (var (tree, project) in projects)
        {
            token.ThrowIfCancellationRequested();
            var roots = tree.GetCompilationUnitRoot(token).Members.OfType<GlobalStatementSyntax>().ToArray();
            if (roots.Length == 0) continue;
            var program = new ArchitectureType($"{project}|<program>|{tree.FilePath}", Path.GetFileName(tree.FilePath),
                "", project, false, CSharpSyntax.Site(roots[0], includeCode: false)) { TopLevel = true, Kind = "file" };
            _programs.Add(tree, program);
            foreach (var call in roots.SelectMany(s => s.DescendantNodes().OfType<InvocationExpressionSyntax>()))
                ReadCall(program.Id, program.Name, false, call, topLevel: true);
        }
        foreach (var repo in repositories) ReadRepository(repo);
        var all = declarations.Select(d => d.ToType()).Concat(_programs.Values).ToLookup(t => t.IsInterface || _participants.Contains(t.Id));
        var edges = _edges.OrderBy(e => e.Key.From, StringComparer.Ordinal).ThenBy(e => e.Key.Kind)
            .ThenBy(e => e.Key.To, StringComparer.Ordinal)
            .Select(e => new ArchitectureEdge(e.Key.From, e.Key.To, e.Key.Kind,
                [.. e.Value.OrderBy(s => s.Source.File, StringComparer.Ordinal).ThenBy(s => s.Source.Line)
                    .ThenBy(s => s.Column).ThenBy(s => s.Detail, StringComparer.Ordinal)])).ToArray();
        return new([.. all[true]], edges) { OtherTypes = [.. all[false]] };
    }

    private void ReadDeclaration(CSharpDeclaration owner, TypeDeclarationSyntax part)
    {
        foreach (var parent in part.BaseList?.Types ?? default)
        {
            Add(owner.Id, Target(parent.Type), owner.IsInterface ? RelationshipKind.Extends : RelationshipKind.Implements,
                parent.Type, $"{part.Identifier} → {parent.Type}");
        }
        // Positional records model property data. Class primary constructor parameters
        // and explicit constructors are possible injection sites.
        Parameters(owner, part.ParameterList, part.Identifier.Text, constructor: part is not RecordDeclarationSyntax);
        foreach (var member in part.Members)
        {
            token.ThrowIfCancellationRequested();
            switch (member)
            {
                case ConstructorDeclarationSyntax ctor:
                    Parameters(owner, ctor.ParameterList, ctor.Identifier.Text, constructor: true);
                    break;
                case MethodDeclarationSyntax method:
                    TypeUses(owner, method.ReturnType, $"Return type of {method.Identifier}");
                    Parameters(owner, method.ParameterList, method.Identifier.Text);
                    break;
                case PropertyDeclarationSyntax property:
                    var attrs = CSharpSyntax.Attributes(property).ToArray();
                    TypeUses(owner, property.Type, $"Property {property.Identifier}",
                        attrs.Find("Inject") != null ? RelationshipKind.Injects : RelationshipKind.Uses);
                    if (attrs.Find("StorageRelationship") is { } link)
                    {
                        var target = link.ArgumentList?.Arguments.Select(a => a.Expression).OfType<TypeOfExpressionSyntax>()
                            .FirstOrDefault()?.Type ?? property.Type;
                        Add(owner.Id, Target(target), RelationshipKind.Links, link, $"Relationship on {property.Identifier}");
                    }
                    break;
                case BaseFieldDeclarationSyntax field:
                    TypeUses(owner, field.Declaration.Type, $"Field {field.Declaration.Variables.FirstOrDefault()?.Identifier}");
                    break;
                case EventDeclarationSyntax ev:
                    TypeUses(owner, ev.Type, $"Event {ev.Identifier}");
                    break;
                case IndexerDeclarationSyntax indexer:
                    TypeUses(owner, indexer.Type, "Indexer result");
                    Parameters(owner, indexer.ParameterList, "indexer");
                    break;
            }
        }
    }

    private void Parameters(CSharpDeclaration owner, BaseParameterListSyntax? list, string name, bool constructor = false)
    {
        if (list == null) return;
        foreach (var parameter in list.Parameters)
            if (parameter.Type is { } type)
                TypeUses(owner, type, $"{name} · parameter {parameter.Identifier}",
                    constructor ? RelationshipKind.Injects : RelationshipKind.Uses);
    }

    private void TypeUses(CSharpDeclaration owner, TypeSyntax syntax, string detail, RelationshipKind kind = RelationshipKind.Uses)
    {
        foreach (var type in CSharpSyntax.ElementTypes(syntax))
        {
            if (type is PredefinedTypeSyntax || type.Ancestors().OfType<GenericNameSyntax>().Any(n =>
                n.Identifier.ValueText is "IRepository" or "IEnvelopeRepository")) continue;
            Add(owner.Id, Target(type), kind, type, detail);
        }
    }

    private void ReadRepository(GenericNameSyntax repository)
    {
        token.ThrowIfCancellationRequested();
        var args = repository.TypeArgumentList.Arguments;
        if (args.Count == 0 || Target(args[0]) is not { } target) return;
        var method = repository.Identifier.ValueText;
        if (method == "AddRelationship" && args.Count >= 2)
            Add(target, Target(args[1]), RelationshipKind.Links, repository, "Registered relationship");
        else if (repository.FirstAncestorOrSelf<TypeDeclarationSyntax>() is { } declaring && symbols.IdOf(declaring) is { } owner)
            Add(owner, target, RelationshipKind.Repository, repository, repository.ToString());
        else if (repository.FirstAncestorOrSelf<GlobalStatementSyntax>() != null &&
            _programs.TryGetValue(repository.SyntaxTree, out var program))
            Add(program.Id, target, RelationshipKind.Repository, repository, repository.ToString());
    }

    private string? Target(TypeSyntax type) =>
        symbols.InterfaceId(symbols.Model(type).GetTypeInfo(type, token).Type as INamedTypeSymbol, type.SyntaxTree);

    private void ReadCall(string owner, string typeName, bool isInterface, InvocationExpressionSyntax call, bool topLevel = false)
    {
        token.ThrowIfCancellationRequested();
        var member = call.Expression switch
        {
            MemberAccessExpressionSyntax access => access.Name,
            MemberBindingExpressionSyntax binding => binding.Name,
            SimpleNameSyntax simple => simple,
            _ => null
        };
        // This check only avoids expensive binding of unrelated framework and library calls.
        if (member is null || !_methods.Contains(member.Identifier.ValueText)) return;
        var model = symbols.Model(call);
        if (model.GetSymbolInfo(call, token).Symbol is not IMethodSymbol { ContainingType.TypeKind: TypeKind.Interface } method ||
            symbols.InterfaceId(method.ContainingType, call.SyntaxTree) is not { } target) return;
        var caller = model.GetEnclosingSymbol(call.SpanStart, token);
        while (caller is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction })
            caller = caller.ContainingSymbol;
        var name = caller is IMethodSymbol { MethodKind: MethodKind.Constructor } ? "constructor" : caller?.Name;
        var origin = topLevel || string.IsNullOrEmpty(name) ? typeName : $"{typeName}.{name}";
        var label = $"{origin} → {method.ContainingType.Name}.{method.Name}()";
        Add(owner, target, RelationshipKind.Calls, member, label,
            !isInterface && !topLevel && caller is IMethodSymbol implementation ? Contract(implementation, call.SyntaxTree) : null);
    }

    // A helper method in the same class does not prove that any particular contract calls the dependency.
    private string? Contract(IMethodSymbol method, SyntaxTree origin)
    {
        if (_implemented.TryGetValue(method, out var cached)) return cached;
        var type = method.ContainingType;
        var name = method.ExplicitInterfaceImplementations.FirstOrDefault()?.Name ?? method.Name;
        var matches = type.AllInterfaces.Where(contract => contract.GetMembers(name).Any(m =>
                SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(m), method)))
            .Select(contract => symbols.InterfaceId(contract, origin)).OfType<string>().Distinct().Take(2).ToArray();
        return _implemented[method] = matches.Length == 1 ? matches[0] : null;
    }

    private void Add(string from, string? to, RelationshipKind kind, SyntaxNode node, string detail, string? contract = null)
    {
        if (to is null || to == from) return;
        var text = node.SyntaxTree.GetText(token);
        var line = text.Lines.GetLineFromPosition(node.SpanStart);
        var start = Math.Max(line.Start, node.SpanStart - 120);
        var snippet = text.ToString(new(start, Math.Min(360, line.End - start))).Trim();
        lock (_edges)
        {
            _participants.Add(from);
            var key = (from, to, kind);
            if (!_edges.TryGetValue(key, out var sites)) _edges.Add(key, sites = []);
            sites.Add(new(detail, new(node.SyntaxTree.FilePath, line.LineNumber + 1, snippet), contract,
                node.SpanStart - line.Start + 1));
        }
    }
}
