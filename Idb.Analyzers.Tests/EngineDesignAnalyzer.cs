// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace InterfaceDB.Development.Tests.Tools.Analyzers;

// Test-only. Run on a combined set of production syntax trees to check
// cross-project conventions without imposing engine rules on applications.
// This test-only instance is constructed explicitly. It must have neither a
// compiler discovery attribute nor entries in the shipped rules inventory.
#pragma warning disable RS1001, RS2008
internal sealed class EngineDesignAnalyzer : DiagnosticAnalyzer
{
    private static DiagnosticDescriptor Rule(string id, string title, string message) =>
        new(id, title, message, "Architecture", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor Flush = Rule("IDBD001", "Use the durable file layer",
        "Direct {0} bypasses file publication and platform-specific flush semantics");
    private static readonly DiagnosticDescriptor Passthrough = Rule("IDBD002", "Use IEncryptor.IsPassthrough",
        "Ask for the pass-through capability instead of testing the EncryptionNone type");
    private static readonly DiagnosticDescriptor Duplicate = Rule("IDBD003", "Reuse the existing interface",
        "Interface {0} with arity {1} has multiple declarations across the engine");

#pragma warning restore RS1001, RS2008

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Flush, Passthrough, Duplicate];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationAction(Analyze);
    }

    private static void Analyze(CompilationAnalysisContext context)
    {
        var declarations = new Dictionary<(string Name, int Arity), List<InterfaceDeclarationSyntax>>();
        foreach (var tree in context.Compilation.SyntaxTrees)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var root = tree.GetRoot(context.CancellationToken);
            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    case InvocationExpressionSyntax call when IsFlush(call, out var name):
                        context.ReportDiagnostic(Diagnostic.Create(Flush, call.GetLocation(), name));
                        break;
                    case IdentifierNameSyntax identifier when identifier.Identifier.ValueText == "EncryptionNone"
                        && IsConcreteTest(identifier):
                        context.ReportDiagnostic(Diagnostic.Create(Passthrough, identifier.GetLocation()));
                        break;
                    case InterfaceDeclarationSyntax declaration:
                        var key = (declaration.Identifier.ValueText, declaration.Arity);
                        if (!declarations.TryGetValue(key, out var group))
                            declarations[key] = group = [];
                        group.Add(declaration);
                        break;
                }
            }
        }

        foreach (var (key, group) in declarations)
        {
            if (group.Count < 2) continue;
            foreach (var declaration in group)
                context.ReportDiagnostic(Diagnostic.Create(Duplicate, declaration.Identifier.GetLocation(),
                    key.Name, key.Arity));
        }
    }

    private static bool IsFlush(InvocationExpressionSyntax call, out string name)
    {
        name = call.Expression switch
        {
            MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
            MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
            IdentifierNameSyntax direct => direct.Identifier.ValueText,
            _ => ""
        };
        if (name == "FlushToDisk") return true;
        if (name != "Flush") return false;
        foreach (var argument in call.ArgumentList.Arguments)
        {
            var value = argument.Expression;
            while (value is ParenthesizedExpressionSyntax parentheses) value = parentheses.Expression;
            if (value.IsKind(SyntaxKind.TrueLiteralExpression)) return true;
        }
        return false;
    }

    private static bool IsConcreteTest(IdentifierNameSyntax name)
    {
        SyntaxNode type = name;
        while (type.Parent is QualifiedNameSyntax or AliasQualifiedNameSyntax or NullableTypeSyntax
               or MemberAccessExpressionSyntax) type = type.Parent;
        return type.Parent is PatternSyntax
            || (type.Parent is BinaryExpressionSyntax binary && binary.Right == type
                && (binary.IsKind(SyntaxKind.IsExpression) || binary.IsKind(SyntaxKind.AsExpression)))
            || (type.Parent is TypeOfExpressionSyntax { Parent: BinaryExpressionSyntax });
    }
}
