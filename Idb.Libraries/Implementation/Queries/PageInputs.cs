// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Reflection;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Repositories;

// Bound values and provider choices live for one request only. A reusable query plan never owns them.
internal sealed record IndexInput(PropertyInfo Property, SearchIndexMode Mode, IndexPageRole Role,
    int Clause, SearchComparisonOperator? Comparison, object? Value, bool Contiguous, int Nearest = 0,
    bool Dependent = false)
{
    public override string ToString() => $"{Role} {Mode} on {Property.Name}";
}

internal sealed class IndexRoute(IndexInput input, string name, IndexPageAccess access, int batch, bool fallback)
{
    internal IndexInput Input => input;
    internal IndexPageAccess Access => access;
    internal int BatchSize => batch;
    internal bool FellBack => fallback;
    internal int Batches;
    internal IndexPageDecision Decision => new(input.Property.Name, input.Mode, input.Role, input.Clause,
        name, access, fallback, Batches);
}

internal sealed class PageInputs
{
    private static readonly PageInputs Ordinary = new();
    private static readonly PageInputs Unfiltered = new() { CanPosition = true };
    internal IndexRoute[] Routes { get; private init; } = [];
    private IndexRoute[] Decisions { get; init; } = [];
    internal string Signature { get; private init; } = "";
    internal bool CanPosition { get; private init; }
    internal IndexInput[] Bounds { get; private init; } = [];
    internal bool CanSeekRange => Bounds.Length != 0;
    internal string? Preferred { get; private init; }
    internal bool UsesRankedOrder => Routes.Length != 0 && Routes.Any(r => r.Input.Role == IndexPageRole.Order &&
        r.Access == IndexPageAccess.Positional);
    internal IndexRoute? Match(int ordinal)
    {
        foreach (var route in Routes) if (route.Input.Clause == ordinal) return route;
        return null;
    }
    internal IReadOnlyList<IndexPageDecision> Describe() => Decisions.Length == 0 ? [] :
        Array.AsReadOnly(Array.ConvertAll(Decisions, r => r.Decision));

    internal static PageInputs Resolve<T>(PageBinding<T> binding, QueryExecutionPlan plan, SearchIndexServices services,
        PaginationRules? settings, int size, int maximum, bool resuming, bool isolated) where T : class
    {
        var query = binding.Query;
        var options = services.Pages;
        bool positional = services.OrderedFactory is IPositionalPageIndexFactory;
        bool supportsPosition = plan.Shape.CanSeek && query.Clauses.Length == 0 &&
            positional && plan.Shape.ResultType == typeof(T);
        bool configured = options.HasIndexRules(typeof(T), settings);
        var first = plan.Order.Length == 0 ? null : plan.Order[0];
        if (!configured)
        {
            // The query binder already validated the declarations. With no input overrides,
            // only an interval on the first ordered field could require further analysis.
            if (!supportsPosition) return Ordinary;
            if (query.Filter is null || query.Filter.Body is ConstantExpression { Value: true }) return Unfiltered;
            if (first is null) return Ordinary;
        }
        var inputs = new List<IndexInput>();
        bool simple = true;
        if (query.Filter is { } filter && filter.Body is not ConstantExpression { Value: true })
            simple = Extract(filter.Body, filter.Parameters[0], inputs);
        bool matchesOrder = simple && (query.Filter is null || query.Filter.Body is ConstantExpression { Value: true } ||
            inputs.Count > 0 && inputs.All(i => i.Contiguous && first?.Property == i.Property));
        bool canPosition = supportsPosition && matchesOrder;
        if (!configured) return canPosition
            ? new() { CanPosition = true, Bounds = inputs.ToArray() } : Ordinary;
        var definitions = SearchIndexDiscovery.Discover(typeof(T));
        foreach (var clause in query.Clauses)
        {
            var definition = definitions.FirstOrDefault(d => d.Path == clause.Property);
            if (definition?.Accessors is not [PropertyInfo field])
                throw new NotSupportedException("Search clauses require a direct property index.");
            bool exact = clause.Mode == SearchIndexMode.Exact;
            inputs.Add(new(field, clause.Mode, IndexPageRole.Match, clause.Ordinal,
                exact ? SearchComparisonOperator.Equal : null, exact ? clause.Value : null,
                exact && Comparable(field, clause.Value), clause.Nearest));
        }
        // A compound order has a single driver. Secondary fields only break ties.
        if (first is not null && query.Clauses.Length == 0 && plan.Shape.CanSeek && !inputs.Any(i => i.Property == first.Property))
        {
            var declared = definitions.First(d => d.Accessors[0].Equals(first.Property)).Mode & SearchIndexMode.All;
            var mode = (declared & SearchIndexMode.Range) != 0 ? SearchIndexMode.Range :
                (SearchIndexMode)((int)declared & -(int)declared);
            inputs.Add(new(first.Property, mode, IndexPageRole.Order, -1, null, null, true));
        }
        QueryFingerprint? signature = null;
        var choices = new List<IndexRoute>();
        foreach (var input in inputs)
        {
            var rule = options.Rule(typeof(T), settings, new(input.Property, input.Mode));
            if (rule.Implementation is null) continue;
            var access = IndexPageAccess.RetainedResults;
            var scalar = (input.Mode & SearchIndexMode.All) != 0;
            if (scalar && isolated && (input.Contiguous || input.Role == IndexPageRole.Order))
            {
                var definition = definitions.FirstOrDefault(d => d.Accessors[0].Equals(input.Property));
                if (definition is not null && (!definition.Protected || services.OrderedFactory.SupportsProtectedInput))
                {
                    access |= IndexPageAccess.OrderedSeek;
                    if (positional) access |= IndexPageAccess.Positional;
                }
            }
            if (input.Mode == SearchIndexMode.FullText && isolated)
                access |= IndexPageAccess.OrderedSeek;
            if (input.Role != IndexPageRole.Order &&
                (input.Mode == SearchIndexMode.Vector ? services.VectorFactory as IIndexCursorCapabilities
                    : scalar && input.Comparison is not null ? services.Properties as IIndexCursorCapabilities : null)
                ?.SupportsCursor(typeof(T), input.Property.Name, input.Mode) == true)
                access |= IndexPageAccess.Native;

            var request = new IndexPageRequest(typeof(T), input.Property.Name, input.Mode, input.Role, input.Clause,
                access, size, maximum, input.Nearest, resuming);
            var provider = Array.Find(options.IndexStrategies, s => s.GetType() == rule.Implementation);
            // A disjunction or negation cannot safely be pushed down as an independent
            // mandatory filter. Keep it in the original predicate, or reject a hard override.
            if (input.Dependent && rule.Required)
                throw new NotSupportedException($"Cannot force an independent index strategy inside a grouped filter on {input.Property.Name}.");
            var delivery = input.Dependent ? null : provider?.Plan(request);
            bool fallback = delivery is null;
            if (delivery is null)
            {
                if (rule.Required)
                    throw new NotSupportedException($"The required pagination strategy is unavailable for {input}.");
                delivery = new(IndexPageAccess.None);
            }
            if (!fallback && (!Enum.IsDefined(delivery.Access) || delivery.Access == IndexPageAccess.None ||
                (delivery.Access & access) == 0 || delivery.BatchSize is < 1 || delivery.BatchSize > size ||
                delivery.BatchSize is not null && delivery.Access != IndexPageAccess.Native))
                throw new InvalidOperationException("The index strategy selected an invalid access path or batch size.");
            var name = fallback ? "automatic" : provider!.Name;
            signature ??= new();
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            signature.Add(rule.Implementation);
            signature.Add(rule.Required ? 1 : 0);
            signature.Add(provider?.Version);
            signature.Add(name);
            signature.Add((int)delivery.Access);
            signature.Add(input.Clause);
            signature.Member(input.Property);
            signature.Add((int)input.Mode);
            if ((delivery.Access & (IndexPageAccess.Positional | IndexPageAccess.OrderedSeek)) != 0)
                signature.Add(services.OrderedFactory.Version);
            choices.Add(new(input, name, delivery.Access, delivery.BatchSize ?? size, fallback));
        }

        if (settings is not null)
        {
            foreach (var (target, rule) in settings.Rules)
                if (target.Property is not null && rule.Required && !inputs.Any(i =>
                    i.Property == target.Property && i.Mode == target.Mode))
                    throw new ArgumentException("A required per-query strategy does not target an active index.");
        }

        // A single compatible driver can also supply the final traversal. An explicit combined policy wins.
        string? preferred = null;
        // A declined preference is diagnostic only. Leave posting, range and final planning free
        // to use exactly the same access paths as an unconfigured request.
        var decisions = choices.ToArray();
        var routes = choices.Exists(static r => r.FellBack)
            ? Array.FindAll(decisions, static r => !r.FellBack) : decisions;
        if (routes.Length != 0 && plan.Shape.CanSeek && routes.All(r => r.Access == routes[0].Access))
            preferred = routes[0].Access switch
            {
                IndexPageAccess.Positional when canPosition => "positional",
                IndexPageAccess.OrderedSeek => "ordered-seek",
                _ => "retained-results"
            };
        return new()
        {
            Routes = routes, Decisions = decisions, Signature = signature?.Digest() ?? "",
            CanPosition = canPosition && routes.All(r => r.Input.Role != IndexPageRole.Filter ||
                r.Access == IndexPageAccess.Positional), Preferred = preferred,
            Bounds = canPosition && query.Filter is not null && routes.All(r =>
                r.Input.Role != IndexPageRole.Filter || r.Access is IndexPageAccess.Positional or IndexPageAccess.OrderedSeek)
                ? inputs.Where(i => i.Role == IndexPageRole.Filter).ToArray() : []
        };
    }

    private static bool Comparable(PropertyInfo field, object? value)
    {
        var type = field.PropertyType;
        return value is IComparable && value.GetType() == type && !type.IsEnum &&
            type != typeof(double) && type != typeof(float) && type != typeof(Half);
    }

    // Only conjunctions can be pushed down as independent eligibility constraints.
    // An OR or a conversion always retains its original predicate and grouping.
    private static bool Extract(Expression expression, ParameterExpression parameter, List<IndexInput> inputs)
    {
        if (expression is BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.And } and)
        {
            bool left = Extract(and.Left, parameter, inputs);
            return Extract(and.Right, parameter, inputs) && left;
        }
        if (expression is BinaryExpression { NodeType: ExpressionType.OrElse or ExpressionType.Or or
            ExpressionType.ExclusiveOr } || expression is UnaryExpression { NodeType: ExpressionType.Not })
        {
            int start = inputs.Count;
            if (expression is BinaryExpression binary)
            {
                Extract(binary.Left, parameter, inputs);
                Extract(binary.Right, parameter, inputs);
            }
            else Extract(((UnaryExpression)expression).Operand, parameter, inputs);
            for (int i = start; i < inputs.Count; i++) inputs[i] = inputs[i] with { Dependent = true };
            return false;
        }
        if (expression is BinaryExpression comparison)
        {
            var (member, value, reverse) = comparison.Left is MemberExpression
                ? (comparison.Left, comparison.Right, false) : (comparison.Right, comparison.Left, true);
            if (member is not MemberExpression { Member: PropertyInfo field } m || m.Expression != parameter ||
                value is not ConstantExpression { Value: { } scalar }) return false;
            var op = comparison.NodeType switch
            {
                ExpressionType.Equal => SearchComparisonOperator.Equal,
                ExpressionType.LessThan => reverse ? SearchComparisonOperator.GreaterThan : SearchComparisonOperator.LessThan,
                ExpressionType.GreaterThan => reverse ? SearchComparisonOperator.LessThan : SearchComparisonOperator.GreaterThan,
                ExpressionType.LessThanOrEqual => reverse ? SearchComparisonOperator.GreaterThanOrEqual : SearchComparisonOperator.LessThanOrEqual,
                ExpressionType.GreaterThanOrEqual => reverse ? SearchComparisonOperator.LessThanOrEqual : SearchComparisonOperator.GreaterThanOrEqual,
                _ => (SearchComparisonOperator?)null
            };
            if (!op.HasValue) return false;
            var mode = op == SearchComparisonOperator.Equal ? SearchIndexMode.Exact : SearchIndexMode.Range;
            inputs.Add(new(field, mode, IndexPageRole.Filter, -1, op, scalar, Comparable(field, scalar)));
            return true;
        }
        if (expression is MethodCallExpression { Object: MemberExpression { Member: PropertyInfo text } property } call &&
            call.Method.DeclaringType == typeof(string) && property.Expression == parameter &&
            call.Arguments.Count > 0 && call.Arguments[0] is ConstantExpression { Value: string needle })
        {
            var (mode, op) = call.Method.Name switch
            {
                nameof(string.StartsWith) => (SearchIndexMode.Prefix, SearchComparisonOperator.StartsWith),
                nameof(string.EndsWith) => (SearchIndexMode.Suffix, SearchComparisonOperator.EndsWith),
                nameof(string.Contains) => (SearchIndexMode.Contains, SearchComparisonOperator.Contains),
                nameof(string.Equals) => (SearchIndexMode.Exact, SearchComparisonOperator.Equal),
                _ => default
            };
            if (mode == 0) return false;
            bool ordinal = call.Arguments.Count == 1 ? mode is SearchIndexMode.Contains or SearchIndexMode.Exact :
                call.Arguments[1] is ConstantExpression { Value: StringComparison.Ordinal };
            inputs.Add(new(text, mode, IndexPageRole.Filter, -1, ordinal ? op : null, needle,
                ordinal && mode is SearchIndexMode.Prefix or SearchIndexMode.Exact));
            return true;
        }
        return false;
    }
}
