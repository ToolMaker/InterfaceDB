// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace InterfaceDB.Tools.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class IndexStartupAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "IDB011";

    private static readonly DiagnosticDescriptor Synchronization = new(
        DiagnosticId, "Choose a persistent index recovery strategy",
        "A persistent index can fall out of sync with its source. Set {0} to ValidateAndRepair, Rebuild or ReplayChanges. " +
        "Keep committed changes, including deletes, in sync.",
        "InterfaceDB.Indexes", DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Synchronization];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static compilation =>
        {
            var storage = compilation.Compilation.GetTypeByMetadataName("InterfaceDB.Engine.Storage.StoragePolicy");
            var tcp = compilation.Compilation.GetTypeByMetadataName("InterfaceDB.Networking.Tcp.Search.TcpSearchIndexPersistence");
            var placement = compilation.Compilation.GetTypeByMetadataName("InterfaceDB.Engine.Indexes.IndexPlacementOptions");
            if (storage is null && tcp is null && placement is null) return;
            compilation.RegisterOperationAction(ctx =>
            {
                var initializer = (IObjectOrCollectionInitializerOperation)ctx.Operation;
                if (initializer.Parent is not (IObjectCreationOperation or IWithOperation)
                    || initializer.Parent.Type is not INamedTypeSymbol owner) return;

                var isTcp = SymbolEqualityComparer.Default.Equals(owner, tcp);
                var isPlacement = SymbolEqualityComparer.Default.Equals(owner, placement);
                if (!isTcp && !isPlacement && !SymbolEqualityComparer.Default.Equals(owner, storage)) return;

                var choice = isPlacement ? "Startup" : "SearchIndexStartup";
                // Do not warn on a copy of an existing TCP registration, or on older
                // package combinations that do not expose a recovery choice.
                if ((isTcp && initializer.Parent is IWithOperation) || owner.GetMembers(choice).IsEmpty) return;

                Location? location = isTcp ? initializer.Parent.Syntax.GetFirstToken().GetLocation() : null;
                foreach (var item in initializer.Initializers)
                {
                    if (item is not ISimpleAssignmentOperation { Target: IPropertyReferenceOperation property } assignment)
                        continue;
                    var name = property.Property.Name;
                    var value = assignment.Value;
                    if (name == choice || (isTcp && name == "StartupPolicy"))
                    {
                        if (value.ConstantValue is not { HasValue: true, Value: null }) return;
                    }
                    else if (name == "UsePersistentSearchIndexCatalog" && value.ConstantValue is { HasValue: true, Value: true }
                        || name == "Location" && isPlacement && IsPersistent(value))
                    {
                        location = property.Syntax.GetLocation();
                    }
                }

                if (location is not null) ctx.ReportDiagnostic(Diagnostic.Create(Synchronization, location, choice));
            }, OperationKind.ObjectOrCollectionInitializer);
        });
    }

    private static bool IsPersistent(IOperation value)
    {
        if (value.ConstantValue is not { HasValue: true, Value: { } choice } ||
            value.Type is not INamedTypeSymbol { TypeKind: TypeKind.Enum } location) return false;
        foreach (var member in location.GetMembers())
            if (member is IFieldSymbol { HasConstantValue: true, Name: "LocalPersistent" or "Remote" or "Synchronized" } field
                && choice.Equals(field.ConstantValue)) return true;
        return false;
    }
}
