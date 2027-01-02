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

// A single grammar feeds cardinality methods, ordinary pages and grouped pages.
// Only explicit eligibility conditions are pushed below a nearest-neighbour cut.
internal sealed class PageBinding<T> where T : class
{
    private readonly QueryArguments _arguments;
    private readonly List<byte> _instructions = [];
    internal MultiIndexQuery<T> Query { get; private set; } = new();
    internal bool Grouped { get; }
    internal LambdaExpression? RuntimeFilter { get; }
    internal Func<string[]>? RuntimePaths { get; }
    internal OrderField[] Order { get; }

    internal PageBinding(Expression<Func<T, bool>>? filter, Expression<Func<T, bool>>? match,
        Expression<Func<T, bool>>[]? branches, QueryOrder<T>? order, bool direct = false,
        Func<QueryArguments, (LambdaExpression Filter, Func<string[]> Paths)>? runtime = null)
    {
        _arguments = new(direct);
        if (runtime is not null)
        {
            _arguments.Shape?.Add("implementation-filter");
            (RuntimeFilter, RuntimePaths) = runtime(_arguments);
            if (HasMarker(RuntimeFilter.Body)) throw new ArgumentException("Put search markers in match or branches.");
        }
        Grouped = branches is not null;
        Order = order?.Fields ?? [];
        if (branches is { Length: 0 or > 16 }) throw new ArgumentException("Supply one to sixteen independent branches.", nameof(branches));
        if (filter is not null)
        {
            if (HasMarker(filter.Body)) throw new ArgumentException("Put search markers in match or branches.", nameof(filter));
            Query = Query.Where(_arguments.Bind(filter));
        }
        if (branches is not null)
        {
            foreach (var branch in branches)
            {
                _arguments.Shape?.Add("branch");
                var bound = _arguments.Bind(branch);
                Clause(bound.Body, bound.Parameters[0]);
            }
        }
        else if (match is not null)
        {
            bool search = HasMarker(match.Body);
            bool scalar = !search && Query.Filter is null && RuntimeFilter is null;
            // A bare scalar predicate and the same named filter share a binding,
            // including when C# selects the generic implementation overload.
            if (!scalar) _arguments.Shape?.Add("match");
            var bound = _arguments.Bind(match);
            if (search) Parse(bound.Body, bound.Parameters[0]);
            else if (scalar) Query = Query.Where(bound);
            else Clause(bound.Body, bound.Parameters[0]);
        }
        foreach (var field in Order)
            if (!SearchIndexDiscovery.Discover(typeof(T)).Any(d => d.Accessors.Count == 1 &&
                d.Accessors[0].Equals(field.Property) && (d.Mode & SearchIndexMode.All) != 0))
                throw new ArgumentException("The ordering property is not a scalar filter index.", nameof(order));
    }

    internal static bool HasMarker(Expression body) => body switch
    {
        MethodCallExpression method => method.Method.DeclaringType == typeof(SearchMarkers),
        // Recognize a marker even in an unsupported expression so validation
        // rejects it on an empty store instead of attempting a scalar delegate.
        BinaryExpression binary => HasMarker(binary.Left) || HasMarker(binary.Right),
        UnaryExpression unary => HasMarker(unary.Operand),
        ConditionalExpression test => HasMarker(test.Test) || HasMarker(test.IfTrue) || HasMarker(test.IfFalse),
        _ => false
    };

    private void Parse(Expression node, ParameterExpression parameter)
    {
        if (node is BinaryExpression b && b.NodeType is ExpressionType.AndAlso or ExpressionType.OrElse
            or ExpressionType.ExclusiveOr or ExpressionType.And or ExpressionType.Or)
        {
            Parse(b.Left, parameter);
            Parse(b.Right, parameter);
            _instructions.Add(b.NodeType switch
            {
                ExpressionType.AndAlso or ExpressionType.And => QueryExecutionPlan.And,
                ExpressionType.OrElse or ExpressionType.Or => QueryExecutionPlan.Or,
                _ => QueryExecutionPlan.Xor
            });
        }
        else
        {
            _instructions.Add((byte)Query.Clauses.Length);
            Clause(node, parameter);
        }
    }

    private void Clause(Expression node, ParameterExpression parameter)
    {
        if (node is MethodCallExpression marker && marker.Method.DeclaringType == typeof(SearchMarkers))
        {
            var property = Expression.Lambda<Func<T, string?>>(marker.Arguments[0], parameter);
            var text = Value<string>(marker.Arguments[1]);
            Query = marker.Method.Name == nameof(SearchMarkers.SimilarTo)
                ? Query.Vector(property, text, marker.Arguments.Count == 3 ? Value<int>(marker.Arguments[2]) : 10)
                : Query.FullText(property, text, marker.Arguments.Count == 3 ? Value<WordMatch>(marker.Arguments[2]) : WordMatch.All);
            return;
        }
        if (node is BinaryExpression { NodeType: ExpressionType.Equal } equal)
        {
            var (left, right) = equal.Right is MemberExpression ? (equal.Right, equal.Left) : (equal.Left, equal.Right);
            if (left is MemberExpression { Member: PropertyInfo } member && member.Expression == parameter &&
                right is ConstantExpression { Value: { } value })
            {
                Query = Query.Add(Expression.Lambda(member, parameter), SearchIndexMode.Exact, value, default, 0);
                return;
            }
        }
        throw new ArgumentException("A branch must be one SimilarTo, FullText or indexed equality. " +
            "Use filter for eligibility, and match for Boolean combinations.");
    }

    private static TValue Value<TValue>(Expression expression) => expression is ConstantExpression { Value: TValue value }
        ? value : throw new ArgumentException("Supply a scalar constant or captured field as the search argument.");

    internal string Values => _arguments.Values!.Digest();

    internal QueryExecutionPlan Plan(SearchIndexServices services, Type result, bool seekAvailable, string location,
        PageConsistency consistency, bool direct, out bool cacheHit)
    {
        var query = Query;
        bool vector = (query.RequestedIndexes & SearchIndexMode.Vector) != 0;
        // Exact and word matches can test membership at each ordered key. A union needs
        // an explicit order because its default ordering starts with the first matching clause.
        bool seek = seekAvailable && RuntimeFilter is null && (query.Clauses.Length == 0 ||
            !vector && services.Ranker is null && (query.Clauses.Length == 1 || Order.Length > 0));
        if (seek && Order.Length > 0 && !services.OrderedFactory.SupportsProtectedInput)
        {
            var definitions = SearchIndexDiscovery.Discover(typeof(T));
            foreach (var field in Order)
                if (definitions.Any(d => d.Path == field.Name && d.Protected)) { seek = false; break; }
        }
        var preferred = vector ? services.VectorFactory.PreferredStrategy :
            seek ? services.OrderedFactory.PreferredStrategy : null;
        var shape = new QueryShape(typeof(T), result, Grouped, query.RequestedIndexes, query.Clauses.Length,
            query.Filter is not null || RuntimeFilter is not null, Order.Length > 0, query.Clauses.Length != 0 && services.Ranker is not null,
            seek, consistency, location, preferred);

        EmbeddingModel?[]? models = null;
        QueryExecutionPlan Compile(string key, QueryPlanPolicy policy)
        {
            var fields = IndexedFilter<T, T>.ReferencedMembers(query.Filter);
            foreach (var field in Order) fields.Add(field.Name);
            return new(key, shape, policy, Order, fields.ToArray(), _instructions.ToArray(),
                direct ? null : SearchProjection.For(query, fields), models);
        }
        // No continuation, retention, page strategy or cost policy in the direct path.
        if (direct) { cacheHit = false; return Compile(string.Empty, new()); }

        var fingerprint = _arguments.Shape!;
        fingerprint.BeginPlan();
        fingerprint.Add(System.Globalization.CultureInfo.CurrentCulture.Name);
        fingerprint.Add("InterfaceDB-page-v1");
        fingerprint.Add(typeof(T));
        fingerprint.Add(typeof(T).Module.ModuleVersionId.ToString("N"));
        fingerprint.Add(result);
        fingerprint.Add(Grouped ? 1 : 0);
        fingerprint.Add((int)consistency);
        fingerprint.Add(location);
        fingerprint.Add(seek ? 1 : 0);
        fingerprint.Add(preferred);
        fingerprint.Provider(services.Pages.Planner, services.Pages.Planner.Version);
        fingerprint.Add(services.Pages.Resolver.Version);
        fingerprint.Add(services.Properties.GetType());
        fingerprint.Add(services.Repositories.GetType());
        if (seek) fingerprint.Add(services.OrderedFactory.Version);
        if (shape.Ranked) fingerprint.Add(services.Ranker!.Version);
        if (vector)
        {
            fingerprint.Add(services.VectorFactory.Version);
            models = new EmbeddingModel?[query.Clauses.Length];
            foreach (var clause in query.Clauses.Where(c => c.Mode == SearchIndexMode.Vector))
            {
                var provider = services.Resolver is null ? services.Embeddings : services.Resolver.Resolve(typeof(T), clause.Property);
                var model = provider?.Model ?? throw new NotSupportedException("A vector query requires an embedding provider.");
                models[clause.Ordinal] = model;
                fingerprint.Add(provider!.GetType());
                fingerprint.Add(model.Name);
                fingerprint.Add(model.Version);
                fingerprint.Add(model.Dimensions);
                fingerprint.Add((int)model.Metric);
            }
        }
        foreach (var field in Order)
        {
            fingerprint.Member(field.Property);
            fingerprint.Add(field.Descending ? 1 : 0);
            fingerprint.Add(field.NullsLast ? 1 : 0);
        }
        var key = fingerprint.Digest();
        var plan = services.Pages.Plans.GetOrAdd(key, () => Compile(key, services.Pages.Planner.Plan(shape)), out cacheHit);
        if (plan.Fingerprint != key || plan.Shape != shape || plan.Policy.MaximumCandidates is < 1 or > 1_000_000)
            throw new InvalidOperationException("The planning provider returned an incompatible query plan.");
        return plan;
    }
}
