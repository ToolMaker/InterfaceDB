// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Reflection;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Queries;
using InterfaceDB.Repositories;

namespace InterfaceDB.Engine.Indexes;

// Owned by one query. Populate ranking and revision before publishing a result
// window. Consumers receive read-only evidence, never this internal builder.
internal sealed class IndexHit(string key, IReadOnlyList<IndexMatch> matches, long revision = 0)
{
    internal string Key { get; private set; } = key;
    internal IReadOnlyList<IndexMatch> Matches { get; } = matches;
    internal int? Rank { get; set; }
    internal double? Score { get; set; }
    internal long Revision { get; set; } = revision;

    // The composition owner replaces a physical cache identity before publication.
    internal void BindApplicationIdentity(string logicalKey, long applicationRevision)
        => (Key, Revision) = (logicalKey, applicationRevision);


    public override string ToString() => $"Index hit ({Matches.Count} matches)";
}

internal sealed partial class SearchIndexStore<TContract> where TContract : class
{
    public string Describe(MultiIndexQuery<TContract> request, bool ranked)
    {
        request.Validate();
        foreach (var clause in request.Clauses)
        {
            if (!_definitions.Any(d => d.Path == clause.Property && (d.Mode & clause.Mode) != 0))
                throw new NotSupportedException($"The requested {clause.Mode} index is unavailable.");
            if (clause.Mode == SearchIndexMode.Vector && Column(clause.Property)?.Space is null)
                throw new NotSupportedException("Vector search requires a registered embedding provider for the property.");
            if (request.Plan?.Models?[clause.Ordinal] is { } model && Column(clause.Property)?.Space?.Model != model)
                throw new InvalidOperationException("The embedding model changed. Reopen and rebuild the index.");
        }
        return string.Join(", ", request.Clauses.Select(c => c.ToString()))
            + (request.Filter is null ? "" : ". Required filter on indexed values before selection")
            + ". Union by physical record. " + (ranked ? "Application ranking" : "Clause order, then native order or ordinal ID");
    }

    // Called only on a new, private snapshot index before the first document.
    // Retain the parsed terms in the caller for selection, never in a cached plan.
    public WordTerm[]?[]? PrepareSnapshotWords(MultiIndexQuery<TContract> request, CancellationToken token)
    {
        WordTerm[]?[]? byClause = null;
        foreach (var clause in request.Clauses)
        {
            if (clause.Mode != SearchIndexMode.FullText) continue;
            var terms = WordAnalyzer.Parse((string)clause.Value, token);
            byClause ??= new WordTerm[request.Clauses.Length][];
            byClause[clause.Ordinal] = terms;
            Column(clause.Property)!.IncludeSnapshotWords(terms);
        }
        return byClause;
    }

    // Take references to immutable index rows under one lock. Never call a
    // provider, application predicate or ranker while the read lock is held.
    public IReadOnlyList<IndexHit> Select(MultiIndexQuery<TContract> request, IMultiIndexRanker? ranker, CancellationToken token,
        IReadOnlySet<string>? visible = null, Func<bool>? isCurrent = null, WordTerm[]?[]? snapshotTerms = null)
    {
        token.ThrowIfCancellationRequested();
        _ = Describe(request, ranker is not null);
        var page = request.Execution;
        if (page is not null && (request.Clauses.Length == 0 || page.Delivery.Traversal != PageTraversal.RetainedResults))
            return ScalarPage(request, token, visible);
        var maximum = request.MaximumCandidates;
        var branches = new List<(IndexClause Clause, IEnumerable<string>? Keys, float[]? Query, WordTerm[]? Terms)>(request.Clauses.Length);
        foreach (var clause in request.Clauses)
        {
            if (clause.Mode == SearchIndexMode.Vector && page is not null) page.QueryCalls++;
            var query = clause.Mode == SearchIndexMode.Vector
                ? Column(clause.Property)!.Space!.Encode((string)clause.Value, token) : null;
            var terms = clause.Mode == SearchIndexMode.FullText
                ? page?.SingleWordTerms ?? snapshotTerms?[clause.Ordinal] ?? WordAnalyzer.Parse((string)clause.Value, token) : null;
            branches.Add((clause, null, query, terms));
        }
        // Capture ordinary closure fields once per enumeration. A property or
        // method on an application object is a residual, never a lock-time lookup.
        var predicate = request.BoundFilter;
        var filter = predicate is null ? null : new RowFilter(_definitions, predicate).Compile();
        var eligible = new Dictionary<string, SearchScalarRow>(StringComparer.Ordinal);
        // The planner can narrow the scalar inventory. An unsupported filter
        // still gets checked in full on indexed values outside the lock.
        var narrow = predicate is not null && IsSimpleFilter(predicate.Body, predicate.Parameters[0]);

        ThrowIfDisposed();
        if (page?.Inputs.Routes.Length > 0) PrepareInputOrders(page, token);
        _lock.EnterReadLock();
        try
        {
            var possible = page is null ? null : ConfiguredFilters(page, maximum, visible, token);
            if (possible is null && narrow) possible = EvaluateBoundedCore(predicate!, maximum);
            // A posting can be a superset. Apply it to every branch as a cheap
            // constraint and still check the complete filter before ranking.
            if (possible is not null && visible is not null) possible.IntersectWith(visible);
            var allowed = possible ?? visible;
            if (page is not null) page.UsedPostings = possible is not null;
            for (int i = 0; i < branches.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var (clause, _, query, terms) = branches[i];
                HashSet<string>? candidates;
                var route = page?.Inputs.Match(clause.Ordinal);
                if (clause.Mode == SearchIndexMode.Exact && route is { Access: not IndexPageAccess.RetainedResults })
                    candidates = ReadInput(route, page!, maximum, allowed, token);
                else if (clause.Mode == SearchIndexMode.Exact)
                {
                    if (route is not null) route.Batches++;
                    var index = _indexes[clause.Property];
                    if (!index.TryNormalizeValue(SearchScalarValues.NormalizeValue(clause.Value)!, out var value))
                        throw new ArgumentException("Incompatible exact query value.");
                    var posted = index.BorrowExact(value);
                    if (posted is null)
                    {
                        branches[i] = (clause, Array.Empty<string>(), query, terms);
                        continue;
                    }
                    if (allowed is null && posted.Count > maximum) throw Limit();
                    // Consume the borrowed posting here. A single branch uses the captured rows
                    // directly. A union only needs a sequence of distinct keys for its evidence.
                    var members = branches.Count == 1 ? null : new List<string>(allowed is null ? posted.Count : 0);
                    bool smaller = allowed is not null && allowed.Count < posted.Count;
                    var check = smaller ? posted : allowed;
                    foreach (var key in smaller ? allowed! : posted)
                    {
                        token.ThrowIfCancellationRequested();
                        if (check is not null && !check.Contains(key)) continue;
                        Capture(key);
                        members?.Add(key);
                    }
                    branches[i] = (clause, members, query, terms);
                    continue;
                }
                else if (clause.Mode == SearchIndexMode.FullText)
                {
                    if (route is not null) route.Batches++;
                    var words = Column(clause.Property)!.Words!;
                    candidates = route?.Access == IndexPageAccess.OrderedSeek
                        ? ReadWordsInOrder(words, terms!, clause.Match, maximum, page!, token, allowed)
                        : words.Match(terms!, clause.Match, maximum, token, allowed, page is not null);
                }
                else candidates = possible;
                branches[i] = (clause, candidates, query, terms);
                if ((candidates?.Count ?? visible?.Count ?? _rows.Count) > maximum) throw Limit();
                var source = (IEnumerable<string>?)candidates ?? (IEnumerable<string>?)visible ?? _rows.Keys;
                foreach (var key in source)
                {
                    token.ThrowIfCancellationRequested();
                    Capture(key);
                }
            }

            void Capture(string key)
            {
                if (page is not null) page.Keys++;
                if (visible is not null && !visible.Contains(key)) return;
                if (!_rows.TryGetValue(key, out var row)) throw new InvalidDataException("Missing indexed row.");
                if (eligible.TryAdd(key, row) && eligible.Count > maximum) throw Limit();
            }
        }
        finally { _lock.ExitReadLock(); }

        if (isCurrent?.Invoke() == false)
            throw new InvalidOperationException("The authorized cache changed while selecting the page. Retry the query.");
        if (page is not null) page.Rows += eligible.Count;
        if (filter is not null)
            foreach (var item in eligible)
            {
                token.ThrowIfCancellationRequested();
                if (!filter(item.Value)) eligible.Remove(item.Key);
            }

        if (page is not null) page.Candidates += eligible.Count;
        // One unranked branch has no union to build. First and Single need
        // only a prefix, but ranking or another clause requires the full set.
        bool direct = page is null && ranker is null && branches.Count == 1;
        var matches = direct ? null : new Dictionary<string, List<IndexMatch>>(StringComparer.Ordinal);
        foreach (var (clause, keys, query, _) in branches)
        {
            token.ThrowIfCancellationRequested();
            if (query is null)
            {
                if (direct)
                {
                    var evidence = Array.AsReadOnly(new[] { new IndexMatch(clause.Ordinal, clause.Property, clause.Mode) });
                    var selected = eligible.Keys.Order(StringComparer.Ordinal).Skip(request.Offset).Take(request.Limit)
                        .Select(key => new IndexHit(key, evidence)).ToArray();
                    token.ThrowIfCancellationRequested();
                    return selected;
                }
                IEnumerable<string> matching = branches.Count == 1 ? eligible.Keys : keys!;
                foreach (var key in matching.Order(StringComparer.Ordinal))
                {
                    token.ThrowIfCancellationRequested();
                    if (branches.Count == 1 || eligible.ContainsKey(key))
                        Add(key, new(clause.Ordinal, clause.Property, clause.Mode));
                }
                continue;
            }
            var column = Column(clause.Property)!;
            var metric = column.Space!.Model.Metric;
            int nearest = direct ? Math.Min(clause.Nearest, request.Offset + request.Limit) : clause.Nearest;
            var selection = SelectNearest(column, eligible, query, nearest, request.AllowApproximate,
                page is null, token, page?.Inputs.Match(clause.Ordinal));
            if (page is not null)
            {
                page.Distances += selection.DistanceEvaluations;
                if (page.Precision != VectorPrecision.Approximate) page.Precision = column.Vectors!.Precision;
            }
            var ordered = selection.Neighbours;
            IndexMatch Evidence(int i) => new(clause.Ordinal, clause.Property, clause.Mode, ordered[i].Score, i + 1, metric);
            if (direct)
            {
                int count = Math.Min(request.Limit, Math.Max(0, ordered.Count - request.Offset));
                var selected = new IndexHit[count];
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    int index = request.Offset + i;
                    selected[i] = new(ordered[index].Key, Array.AsReadOnly(new[] { Evidence(index) }));
                }
                return selected;
            }
            for (int i = 0; i < ordered.Count; i++) Add(ordered[i].Key, Evidence(i));
        }
        var membership = request.Plan;
        var hits = (membership is null ? matches!.AsEnumerable() : matches!.Where(p => membership.Includes(p.Value)))
            .Select(static p => new IndexHit(p.Key, p.Value.AsReadOnly())).ToArray();
        token.ThrowIfCancellationRequested();
        if (ranker is not null)
        {
            var evidence = Array.AsReadOnly(hits.Select(h => h.Matches).ToArray());
            if (page is not null) page.RankerCalls++;
            var scores = ranker.Score(evidence, token);
            if (scores is null || scores.Count != hits.Length)
                throw new InvalidDataException("The ranker must return one score per candidate.");
            for (int i = 0; i < hits.Length; i++)
            {
                var score = scores[i];
                if (!double.IsFinite(score)) throw new InvalidDataException("An aggregate score must be finite.");
                hits[i].Score = score;
            }
            Array.Sort(hits, static (x, y) =>
            {
                int order = Nullable.Compare(y.Score, x.Score);
                return order != 0 ? order : string.CompareOrdinal(x.Key, y.Key);
            });
            for (int i = 0; i < hits.Length; i++) hits[i].Rank = i + 1;
        }
        token.ThrowIfCancellationRequested();
        if (page is not null)
        {
            if (page.Plan.Order.Length != 0) SortHits(hits, eligible, page.Plan.Order);
            return page.Retain(hits, token);
        }
        if (request.Offset == 0 && hits.Length <= request.Limit) return hits;
        var start = Math.Min(request.Offset, hits.Length);
        return new ArraySegment<IndexHit>(hits, start, Math.Min(hits.Length - start, request.Limit));

        void Add(string key, IndexMatch hit)
        {
            if (!matches!.TryGetValue(key, out var evidence)) matches.Add(key, evidence = []);
            evidence.Add(hit);
        }
        InvalidOperationException Limit() => page is null
            ? new InvalidOperationException("The candidate window is too large. Narrow the search or raise MaximumCandidates.")
            : new QueryBudgetExceededException("The candidate budget was exhausted. Narrow the search.");
    }

    private static bool IsSimpleFilter(Expression expression, ParameterExpression row)
        => expression switch
        {
            BinaryExpression test when test.Method is null || test.Method.DeclaringType == typeof(string)
                => (test.NodeType is ExpressionType.Equal or ExpressionType.NotEqual or ExpressionType.GreaterThan
                    or ExpressionType.GreaterThanOrEqual or ExpressionType.LessThan or ExpressionType.LessThanOrEqual
                    or ExpressionType.AndAlso or ExpressionType.OrElse) &&
                    IsSimpleFilter(test.Left, row) && IsSimpleFilter(test.Right, row),
            MethodCallExpression { Object: MemberExpression member } call
                when member.Expression == row && call.Arguments.All(a => a is ConstantExpression)
                => SearchIndexExpressions.TryReadOrdinalStringSearch(call, out _, out _, out _),
            MemberExpression member => member.Expression == row,
            ConstantExpression => true,
            UnaryExpression { NodeType: ExpressionType.Convert, Method: null } cast => IsSimpleFilter(cast.Operand, row),
            _ => false
        };

    // Bind only the getter chains already approved by IndexedFilter. Keep
    // captures, conversions, string operators and boolean short-circuiting.
    private sealed class RowFilter(IReadOnlyList<SearchIndexDefinition> definitions,
        Expression<Func<TContract, bool>> predicate) : ExpressionVisitor
    {
        private static readonly MethodInfo GetValue =
            ((MethodCallExpression)((Expression<Func<SearchScalarRow, object?>>)(row => row.Get(0))).Body).Method;
        private readonly ParameterExpression _row = Expression.Parameter(typeof(SearchScalarRow), "row");

        internal Func<SearchScalarRow, bool> Compile() => SearchPredicateCompiler<SearchScalarRow>.Compile(
            Expression.Lambda<Func<SearchScalarRow, bool>>(Visit(predicate.Body)!, _row));

        protected override Expression VisitParameter(ParameterExpression node)
            => node == predicate.Parameters[0]
                ? throw new NotSupportedException("A required filter must read indexed members directly.") : base.VisitParameter(node);

        protected override Expression VisitMember(MemberExpression node)
        {
            for (int i = 0; i < definitions.Count; i++)
            {
                var path = definitions[i].Accessors;
                Expression? cursor = node;
                for (int j = path.Count - 1; j >= 0; j--)
                {
                    if (cursor is not MemberExpression access || !access.Member.Equals(path[j])) { cursor = null; break; }
                    cursor = access.Expression;
                }
                if (cursor != predicate.Parameters[0]) continue;
                Expression value = Expression.Call(_row, GetValue, Expression.Constant(i));
                var type = Nullable.GetUnderlyingType(node.Type) ?? node.Type;
                if (type.IsEnum)
                {
                    var raw = Enum.GetUnderlyingType(type);
                    value = Expression.Convert(value, type == node.Type ? raw : typeof(Nullable<>).MakeGenericType(raw));
                }
                return Expression.Convert(value, node.Type);
            }
            return base.VisitMember(node);
        }
    }
}

// Read compiler-generated closure fields only. Visiting the owner first also
// handles nested display classes without invoking application getters.
internal sealed class SearchFilterValues : ExpressionVisitor
{
    internal static Expression<Func<T, bool>> Bind<T>(Expression<Func<T, bool>> filter)
        => (Expression<Func<T, bool>>)new SearchFilterValues().Visit(filter)!;

    protected override Expression VisitMember(MemberExpression node)
    {
        node = (MemberExpression)base.VisitMember(node);
        if (node is { Member: FieldInfo { IsStatic: false } field, Expression: ConstantExpression { Value: { } target } }
            && target.GetType() == field.DeclaringType
            && target.GetType().IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false))
        {
            object? value = field.GetValue(target);
            if (value is not null && Nullable.GetUnderlyingType(node.Type) is { } underlying)
                return Expression.Convert(Expression.Constant(value, underlying), node.Type);
            return Expression.Constant(value, node.Type);
        }
        return node;
    }
}
