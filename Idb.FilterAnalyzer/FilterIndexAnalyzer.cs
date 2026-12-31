using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace InterfaceDB.Tools.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class FilterIndexAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "IDB006";
    public const string OpaqueDiagnosticId = "IDB007";

    private static readonly DiagnosticDescriptor Missing = new(
        DiagnosticId, "Filter property is not indexed",
        "Property '{0}' is not defined as a filter index on '{1}'. Declare [SearchIndex] or apply Where to the returned rows on the client.",
        "InterfaceDB.Queries", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor Opaque = new(
        OpaqueDiagnosticId, "Filter must expose the indexed properties it reads",
        "A repository filter must read indexed properties directly. Apply predicates that need the whole object to the returned rows with Where on the client.",
        "InterfaceDB.Queries", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Missing, Opaque];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(Analyze, OperationKind.Invocation);
    }

    private static void Analyze(OperationAnalysisContext context)
    {
        var call = (IInvocationOperation)context.Operation;
        var method = call.TargetMethod;
        if (!IsFilterCall(method)) return;
        foreach (var argument in call.Arguments)
        {
            if (argument.IsImplicit || argument.Parameter?.Type is not INamedTypeSymbol { Name: "Expression", Arity: 1 } expression
                || expression.ContainingNamespace.ToDisplayString() != "System.Linq.Expressions") continue;

            var lambda = Resolve(argument.Value, context);
            if (lambda is null || lambda.Symbol.Parameters.Length != 1) continue;
            var parameter = lambda.Symbol.Parameters[0];
            var row = parameter.Type as INamedTypeSymbol;
            var contract = method.IsGenericMethod ? RepositoryContract(method.ContainingType) : null;
            foreach (var node in lambda.Body.DescendantsAndSelf())
            {
                if (node is IParameterReferenceOperation reference
                    && SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter))
                    Check(reference, row, contract, context);
            }
        }
    }

    private static INamedTypeSymbol? RepositoryContract(INamedTypeSymbol owner)
    {
        var api = IsApi(owner) ? owner : owner.AllInterfaces.FirstOrDefault(IsApi);
        return api is { Arity: 1 } && api.TypeArguments[0] is INamedTypeSymbol { TypeKind: TypeKind.Interface } contract
            ? contract : null;
    }

    private static bool IsFilterCall(IMethodSymbol method)
    {
        switch (method.Name)
        {
            case "QueryAsync" or "QueryManyAsync" or "QueryFirstAsync" or "QuerySingleAsync"
                or "QuerySingleOrDefaultAsync" or "SearchFirstAsync" or "SearchManyAsync"
                or "SearchAsync" or "ExplainSearch":
            case "SubscribeCreated" or "SubscribeChanged" or "SubscribeDeleted":
            case "Where" or "WhereRelatedAsync" or "JoinAsync" or "ExplainAsync":
                break;
            default:
                return false;
        }

        var owner = method.ContainingType;
        if (IsApi(owner)) return true;
        if (method.Name == "Where") return false; // Never inspect LINQ on a result stream.
        // Match a concrete implementation, not an unrelated overload with a similar name.
        foreach (var contract in owner.AllInterfaces)
        {
            if (!IsApi(contract)) continue;
            foreach (var slot in contract.GetMembers(method.Name))
                if (SymbolEqualityComparer.Default.Equals(
                    owner.FindImplementationForInterfaceMember(slot)?.OriginalDefinition, method.OriginalDefinition))
                    return true;
        }
        return false;
    }

    private static bool IsApi(INamedTypeSymbol type)
        => type.MetadataName switch
        {
            "IRepository`1" => type.ContainingNamespace.ToDisplayString() == "InterfaceDB.Repositories",
            "IIndexManager`1" => type.ContainingNamespace.ToDisplayString() == "InterfaceDB.Engine.Indexes",
            "IRelationship`3" or "RelationshipTarget`1" or "RelationshipSource`3" =>
                type.ContainingNamespace.ToDisplayString() == "InterfaceDB.Repositories.Relationships",
            "IRepositoryNotifications`1" or "RepositoryNotificationExtensions" =>
                type.ContainingNamespace.ToDisplayString() == "InterfaceDB.Repositories.Notifications",
            _ => false
        };

    private static IAnonymousFunctionOperation? Resolve(IOperation? value, OperationAnalysisContext context)
    {
        while (value is IConversionOperation conversion) value = conversion.Operand;
        if (value is IAnonymousFunctionOperation inline) return inline;

        // Check a directly initialized expression as well as an inline lambda. Dynamic
        // builders, mutable fields and values assigned elsewhere are checked at runtime.
        var symbol = value switch
        {
            ILocalReferenceOperation local => (ISymbol)local.Local,
            IFieldReferenceOperation { Field.IsReadOnly: true } field => field.Field,
            IPropertyReferenceOperation { Property.SetMethod: null } property => property.Property,
            _ => null
        };
        if (symbol is null || symbol.DeclaringSyntaxReferences.Length != 1) return null;
        var declaration = symbol.DeclaringSyntaxReferences[0].GetSyntax(context.CancellationToken);
        var initializer = declaration switch
        {
            VariableDeclaratorSyntax variable => variable.Initializer?.Value,
            PropertyDeclarationSyntax property => property.Initializer?.Value ?? property.ExpressionBody?.Expression,
            _ => null
        };
        if (initializer is not LambdaExpressionSyntax syntax) return null;
        var model = context.Operation.SemanticModel;
        if (model is null || model.SyntaxTree != syntax.SyntaxTree) return null;
        if (symbol is ILocalSymbol && declaration.FirstAncestorOrSelf<BlockSyntax>() is { } block
            && block.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a =>
                a.Left is IdentifierNameSyntax id && id.Identifier.ValueText == symbol.Name
                && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id, context.CancellationToken).Symbol, symbol)))
            return null;
        return model.GetOperation(syntax, context.CancellationToken) as IAnonymousFunctionOperation;
    }

    private static void Check(IParameterReferenceOperation reference, INamedTypeSymbol? row, INamedTypeSymbol? contract,
        OperationAnalysisContext context)
    {
        // nameof(row.Member) is a compile-time string, never a read of Member.
        for (var ancestor = reference.Parent; ancestor is not null and not IAnonymousFunctionOperation; ancestor = ancestor.Parent)
            if (ancestor is INameOfOperation) return;
        // The closed type decides which indexes a generic repository has.
        // Passing the entire row to an opaque helper is invalid for every T.
        if (row is null)
        {
            IOperation root = reference;
            while (root.Parent is IConversionOperation { OperatorMethod: null } cast) root = cast;
            if (root.Parent is not (IPropertyReferenceOperation or IFieldReferenceOperation))
                context.ReportDiagnostic(Diagnostic.Create(Opaque, reference.Syntax.GetLocation()));
            return;
        }
        IOperation current = reference;
        INamedTypeSymbol parent = row;
        var nested = false;
        string? path = null;
        while (true)
        {
            while (current.Parent is IConversionOperation { OperatorMethod: null } cast) current = cast;
            if (current.Parent is not IMemberReferenceOperation member || member.Instance != current
                || member is not (IFieldReferenceOperation or IPropertyReferenceOperation))
            {
                if (path is null) context.ReportDiagnostic(Diagnostic.Create(Opaque, reference.Syntax.GetLocation()));
                else context.ReportDiagnostic(Diagnostic.Create(Missing, current.Syntax.GetLocation(), path, row.Name));
                return;
            }

            path = path is null ? member.Member.Name : path + "." + member.Member.Name;
            var kind = IndexDeclaration.Classify(parent, member.Member, nested);
            if (!nested && kind == IndexDeclaration.Kind.Missing && contract is not null)
                kind = IndexDeclaration.ContractIndex(row, member.Member, contract);
            if (kind == IndexDeclaration.Kind.Indexed) return;
            if (kind != IndexDeclaration.Kind.Container || member.Type is not INamedTypeSymbol child)
            {
                var location = member.Syntax is MemberAccessExpressionSyntax access
                    ? access.Name.GetLocation() : member.Syntax.GetLocation();
                context.ReportDiagnostic(Diagnostic.Create(Missing, location, path, row.Name));
                return;
            }
            current = member;
            nested = true;
            parent = child;
        }
    }
}
