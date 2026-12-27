using Idb.Core.Abstractions.Indexes;
using Idb.Core.Indexes;
using Idb.Storage.Abstractions.Memory;
using System.Buffers;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Serialization;

namespace Idb.Libraries.Implementation.Indexes;

internal sealed partial class SearchIndexStore<TContract> : IDisposable
    where TContract : class
{
    private static readonly ConditionalWeakTable<Expression, Func<object?>> ConstantEvaluators = new();
    private static readonly ConditionalWeakTable<Expression, QueryStructure> QueryStructures = new();
    private static readonly ConditionalWeakTable<Expression, MemberPath> MemberPaths = new();
    private readonly IReadOnlyList<SearchIndexDefinition> _definitions;
    private readonly Dictionary<string, IPropertyIndex> _indexes;
    private readonly IPropertyIndex[] _indexesByDefinition;
    private readonly Type[] _valueTypes;
    private readonly byte[] _schemaFingerprint;
    private readonly ReaderWriterLockSlim _lock = new();
    private readonly SearchQueryPlannerOptions _plannerOptions;
    // One owner and one lock for the resident rows and their property postings.
    private readonly IIndexRepository<ScalarRow> _rows;
    private int _disposed;

    public SearchIndexStore(SearchQueryPlannerOptions? plannerOptions = null, SearchIndexServices? services = null)
        : this(plannerOptions, SearchIndexDiscovery.Discover(typeof(TContract)), services) { }

    internal SearchIndexStore(SearchQueryPlannerOptions? plannerOptions, IReadOnlyList<SearchIndexDefinition> definitions,
        SearchIndexServices? services = null)
    {
        services ??= SearchIndexServices.Default;
        _plannerOptions = plannerOptions ?? SearchQueryPlannerOptions.MetadataOnly;
        _definitions = definitions;
        _valueTypes = _definitions.Select(static definition => definition.ValueType).ToArray();
        _schemaFingerprint = ComputeSchemaFingerprint(typeof(TContract), _definitions);
        _indexesByDefinition = new IPropertyIndex[_definitions.Count];
        _indexes = new Dictionary<string, IPropertyIndex>(_definitions.Count, StringComparer.Ordinal);
        try
        {
            for (var index = 0; index < _definitions.Count; index++)
            {
                var definition = _definitions[index];
                var propertyIndex = services.Properties.Create(definition.ValueType, (IndexFeatures)definition.Mode)
                    ?? throw new InvalidOperationException("The index factory returned no index.");
                _indexesByDefinition[index] = propertyIndex;
                _indexes[definition.Path] = propertyIndex;
            }
            _rows = services.Repositories.CreateIndexRepository<ScalarRow>()
                ?? throw new InvalidOperationException("The index repository factory returned no repository.");
            if (_rows.Count != 0)
                throw new InvalidOperationException("Index repositories must start empty.");
        }
        catch
        {
            _rows?.Dispose();
            foreach (var index in _indexesByDefinition)
                index?.Dispose();
            _lock.Dispose();
            throw;
        }
    }

    public bool HasIndexes => _indexes.Count > 0;

    internal IReadOnlyList<Type> ValueTypes => _valueTypes;

    internal ReadOnlyMemory<byte> SchemaFingerprint => _schemaFingerprint;

    internal int IndexedObjectCount
    {
        get
        {
            ThrowIfDisposed();
            _lock.EnterReadLock();
            try
            {
                return _rows.Count;
            }
            finally
            {
                _lock.ExitReadLock();
            }
        }
    }

    internal IDisposable BeginBulkLoad()
    {
        ThrowIfDisposed();
        _lock.EnterWriteLock();
        try
        {
            foreach (var index in _indexes.Values)
            {
                index.BeginBulkLoad();
            }

            return new BulkLoadScope(this);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public void Clear()
    {
        ThrowIfDisposed();
        _lock.EnterWriteLock();
        try
        {
            ClearCore();
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _lock.EnterWriteLock();
        try
        {
            _rows.Dispose();
            foreach (var index in _indexes.Values)
            {
                index.Dispose();
            }
        }
        finally
        {
            _lock.ExitWriteLock();
            _lock.Dispose();
        }
    }

    public void Upsert(string physicalKey, TContract entity)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(entity);
        if (string.IsNullOrWhiteSpace(physicalKey) || !HasIndexes)
        {
            return;
        }

        UpsertOwnedValues(physicalKey, ExtractValues(entity));
    }

    internal object?[] ExtractValues(TContract entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var values = new object?[_definitions.Count];
        for (var index = 0; index < _definitions.Count; index++)
        {
            values[index] = NormalizeValue(_definitions[index].Getter(entity));
        }

        return values;
    }

    internal void UpsertValues(string physicalKey, IReadOnlyList<object?> values)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalKey);
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count != _definitions.Count)
        {
            throw new ArgumentException("The persisted index value count does not match the index schema.", nameof(values));
        }

        if (!HasIndexes)
        {
            return;
        }

        var ownedValues = new object?[values.Count];
        for (var index = 0; index < values.Count; index++)
        {
            ownedValues[index] = NormalizeValue(values[index]);
        }

        UpsertOwnedValues(physicalKey, ownedValues);
    }

    // A trusted projection decoder relinquishes its newly allocated scalar array.
    // Never expose this path to callers that may retain or edit the array.
    internal void UpsertDecodedValues(string physicalKey, object?[] values)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalKey);
        if (values.Length != _definitions.Count)
            throw new ArgumentException("Projected values do not match the index schema.", nameof(values));
        for (var i = 0; i < values.Length; i++) values[i] = NormalizeValue(values[i]);
        UpsertOwnedValues(physicalKey, values);
    }

    // Extraction already creates a private, normalized array. Catalog imports still copy above.
    private void UpsertOwnedValues(string physicalKey, object?[] values)
    {
        _lock.EnterWriteLock();
        try
        {
            var replacing = _rows.TryGetValue(physicalKey, out var previousValues);
            for (var index = 0; index < values.Length; index++)
            {
                var value = values[index];
                var previousValue = replacing ? previousValues.Get(index) : null;
                if (Equals(previousValue, value))
                {
                    continue;
                }

                if (previousValue is not null)
                {
                    _indexesByDefinition[index].Remove(previousValue, physicalKey);
                }

                if (value is not null)
                {
                    _indexesByDefinition[index].Add(value, physicalKey);
                }
            }

            _rows.Upsert(physicalKey, new ScalarRow(values));
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    internal IReadOnlyDictionary<string, object?[]> GetValuesSnapshot()
    {
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            var snapshot = new Dictionary<string, object?[]>(_rows.Count, StringComparer.Ordinal);
            foreach (var (key, row) in _rows.Rows) snapshot.Add(key, row.Copy());
            return snapshot;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    internal object?[]? GetValues(string physicalKey)
    {
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            return _rows.TryGetValue(physicalKey, out var values)
                ? values.Copy()
                : null;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    // The repository owns these immutable scalar rows. An upsert replaces the
    // entire array. A projected search borrows the same row outside the lock.
    internal readonly struct ScalarRow
    {
        private readonly object?[] _values;
        internal ScalarRow(object?[] values) => _values = values;
        internal object? Get(int slot) => _values[slot];
        internal ReadOnlySpan<object?> Values => _values;
        internal object?[] Copy() => (object?[])_values.Clone();
    }

    // Snapshot the immutable row handles only. All encoding and I/O happens after the lock.
    internal KeyValuePair<string, ScalarRow>[] CaptureScalarRows()
    {
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            var rows = new KeyValuePair<string, ScalarRow>[_rows.Count];
            _rows.CopyTo(rows);
            return rows;
        }
        finally { _lock.ExitReadLock(); }
    }

    internal void ReadScalarRows(ReadOnlySpan<string> keys, Span<ScalarRow> destination)
    {
        ThrowIfDisposed();
        if (keys.Length > destination.Length) throw new ArgumentException("Missing scalar row slots.", nameof(destination));
        _lock.EnterReadLock();
        try
        {
            for (int i = 0; i < keys.Length; i++)
            {
                if (!_rows.TryGetValue(keys[i], out var values))
                    throw new InvalidDataException("Index has no corresponding stored record.");
                destination[i] = values;
            }
        }
        finally { _lock.ExitReadLock(); }
    }

    public void Remove(string physicalKey)
    {
        ThrowIfDisposed();
        _lock.EnterWriteLock();
        try
        {
            RemoveCore(physicalKey);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public HashSet<string>? TryEvaluate(Expression<Func<TContract, bool>> expression)
        => TryEvaluateBounded(expression, int.MaxValue);

    internal HashSet<string>? TryEvaluateBounded(Expression<Func<TContract, bool>> expression, int maximumEstimate)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            var plan = BuildPlan(expression.Body);
            return plan.EstimatedCount > maximumEstimate ? null : plan.Execute();
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    // The ordinal trie cannot evaluate a culture-sensitive string operation. Filter
    // the original indexed values instead. Never execute caller code under the lock.
    internal HashSet<string>? TryFilterIndexedText(Expression<Func<TContract, bool>> predicate,
        CancellationToken cancellationToken, int concurrency = 1, IReadExecutionPolicy? executionPolicy = null)
    {
        var slot = FindTextSlot(predicate.Body, out var prefix, out var text);
        if (slot < 0) return null;

        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        var comparison = CultureInfo.CurrentCulture.CompareInfo;
        var degree = Math.Min(8, Math.Min(concurrency, Environment.ProcessorCount));
        // Bound the parallel snapshot to 2 MiB of references on a 64-bit runtime.
        // Small searches and low-concurrency configurations keep the sequential path.
        const int minimumRows = 16_384;
        const int maximumRows = 131_072;
        KeyValuePair<string, ScalarRow>[]? rows = null;
        try
        {
            int total;
            _lock.EnterReadLock();
            try
            {
                total = _rows.Count;
                if (degree < 2 || total is < minimumRows or > maximumRows)
                {
                    var matches = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var (key, values) in _rows.Rows)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (Matches(values.Get(slot))) matches.Add(key);
                    }
                    return matches;
                }

                // Upserts replace the whole owned array. No worker needs a lock or
                // reads mutable dictionary state after taking this snapshot.
                rows = ArrayPool<KeyValuePair<string, ScalarRow>>.Shared.Rent(total);
                _rows.CopyTo(rows.AsSpan(0, total));
            }
            finally
            {
                _lock.ExitReadLock();
            }

            // The strategy belongs to the application. Invoke it outside the index lock.
            cancellationToken.ThrowIfCancellationRequested();
            using var reservation = ReadWorkerBudget.Shared.Acquire(ReadWorkKind.IndexedTextFilter, total,
                Math.Min(degree, total / 4_096), executionPolicy);
            var parts = reservation.Degree;
            if (parts == 1)
            {
                var matches = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < total; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Matches(rows[i].Value.Get(slot))) matches.Add(rows[i].Key);
                }
                return matches;
            }
            var counts = new int[parts];
            Parallel.For(0, parts, new ParallelOptions
            {
                TaskScheduler = TaskScheduler.Default,
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = parts
            }, part =>
            {
                var start = part * total / parts;
                var end = (part + 1) * total / parts;
                var next = start;
                for (var i = start; i < end; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Matches(rows[i].Value.Get(slot))) rows[next++] = rows[i];
                }
                counts[part] = next - start;
            });

            // Compact within each slice, then merge in dictionary order even when
            // workers finish out of order. The caller rechecks the full predicate.
            var result = new HashSet<string>(counts.Sum(), StringComparer.Ordinal);
            for (var part = 0; part < parts; part++)
            {
                var start = part * total / parts;
                for (var i = 0; i < counts[part]; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    result.Add(rows[start + i].Key);
                }
            }
            return result;
        }
        finally
        {
            if (rows is not null)
                ArrayPool<KeyValuePair<string, ScalarRow>>.Shared.Return(rows, clearArray: true);
        }

        // Include null candidates so the caller's expression controls null behavior.
        bool Matches(object? item) => item is not string value ||
            (prefix ? comparison.IsPrefix(value, text) : comparison.IsSuffix(value, text));
    }

    internal SearchQueryPlanExplanation? ExplainIndexedText(Expression<Func<TContract, bool>> predicate)
    {
        var slot = FindTextSlot(predicate.Body, out var prefix, out _);
        return slot < 0 ? null : new(
            $"Scan indexed values of {_definitions[slot].Path} for current-culture {(prefix ? "prefix" : "suffix")}, then recheck materialized candidates.",
            true, null, IndexedObjectCount, 1);
    }

    private int FindTextSlot(Expression body, out bool prefix, out string text)
    {
        prefix = false;
        text = string.Empty;
        if (body is not MethodCallExpression
            {
                Object: MemberExpression { Expression: ParameterExpression } member,
                Arguments: [ConstantExpression { Value: string literal }],
                Method.Name: nameof(string.StartsWith) or nameof(string.EndsWith)
            } call || call.Method.DeclaringType != typeof(string)
            || literal.Length == 0 || member.Member.DeclaringType != typeof(TContract))
            return -1;
        prefix = call.Method.Name == nameof(string.StartsWith);
        text = literal;
        var mode = prefix ? SearchIndexMode.Prefix : SearchIndexMode.Suffix;
        for (var i = 0; i < _definitions.Count; i++)
        {
            var definition = _definitions[i];
            if (definition.Path == member.Member.Name && definition.ValueType == typeof(string)
                && (definition.Mode & mode) != 0) return i;
        }
        return -1;
    }

    internal string Explain(Expression<Func<TContract, bool>> expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            return BuildPlan(expression.Body).Explain();
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    internal SearchQueryPlanExplanation ExplainPlan(Expression<Func<TContract, bool>> expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            var plan = BuildPlan(expression.Body);
            return new SearchQueryPlanExplanation(
                plan.Explain(),
                plan.Kind is not SearchQueryPlanKind.FullScan,
                plan.EstimatedCount,
                plan.EstimatedCost,
                plan.ResidualPredicateCount);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    private SearchQueryPlan BuildPlan(Expression expression)
    {
        expression = StripConvert(expression);
        if (expression is BinaryExpression { NodeType: ExpressionType.AndAlso })
        {
            return BuildAndPlan(expression);
        }

        if (expression is BinaryExpression { NodeType: ExpressionType.OrElse })
        {
            return BuildOrPlan(expression);
        }

        return TryCreateAccessPath(expression)?.ToPlan()
            ?? SearchQueryPlan.FullScan(
                _rows.Count,
                _plannerOptions.ObjectLoadCost);
    }

    private SearchQueryPlan BuildAndPlan(Expression expression)
    {
        var structure = GetQueryStructure(expression);
        var terms = structure.Terms;
        var candidates = new List<SearchQueryPlan>(terms.Count);
        var coveredTerms = new bool[terms.Count];
        var bestRanges = FindBestCombinedRanges(structure);
        foreach (var combinedRange in bestRanges.Values)
        {
            candidates.Add(combinedRange.AccessPath.ToPlan());
            coveredTerms[combinedRange.LeftIndex] = true;
            coveredTerms[combinedRange.RightIndex] = true;
        }

        var explicitResidualCount = 0;
        for (var index = 0; index < terms.Count; index++)
        {
            if (coveredTerms[index])
            {
                continue;
            }

            var plan = BuildPlan(terms[index]);
            if (plan.Kind is SearchQueryPlanKind.FullScan)
            {
                explicitResidualCount += Math.Max(1, plan.ResidualPredicateCount);
            }
            else
            {
                candidates.Add(plan);
            }
        }

        if (candidates.Count == 0)
        {
            return SearchQueryPlan.FullScan(
                _rows.Count,
                _plannerOptions.ObjectLoadCost,
                Math.Max(1, explicitResidualCount));
        }

        candidates.Sort(static (left, right) =>
        {
            var cardinality = left.EstimatedCount.CompareTo(right.EstimatedCount);
            return cardinality != 0
                ? cardinality
                : left.EstimatedCost.CompareTo(right.EstimatedCost);
        });

        var selected = new List<SearchQueryPlan> { candidates[0] };
        var residualCount = explicitResidualCount + candidates[0].ResidualPredicateCount;
        var currentEstimate = candidates[0].EstimatedCount;
        for (var index = 1; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            residualCount += candidate.ResidualPredicateCount;
            if (!SearchQueryCostModel.ShouldIntersect(
                    _rows.Count,
                    currentEstimate,
                    candidate,
                    _plannerOptions,
                    out var intersectionEstimate))
            {
                residualCount += candidate.CoveredPredicateCount;
                continue;
            }

            selected.Add(candidate);
            currentEstimate = intersectionEstimate;
        }

        if (selected.Count == 1)
        {
            return selected[0].WithResidualPredicates(residualCount);
        }

        var estimatedCost = selected.Sum(static plan => plan.EstimatedCost)
            + selected.Skip(1).Sum(plan =>
                Math.Min(selected[0].EstimatedCount, plan.EstimatedCount)
                * SearchQueryCostModel.HashCandidateCost);
        return SearchQueryPlan.Intersection(
            selected,
            currentEstimate,
            estimatedCost,
            residualCount);
    }

    private SearchQueryPlan BuildOrPlan(Expression expression)
    {
        var branches = GetQueryStructure(expression).Terms;
        var plans = new List<SearchQueryPlan>(branches.Count);
        foreach (var branch in branches)
        {
            var plan = BuildPlan(branch);
            if (plan.Kind is SearchQueryPlanKind.FullScan)
            {
                return SearchQueryPlan.FullScan(
                    _rows.Count,
                    _plannerOptions.ObjectLoadCost,
                    plans.Sum(static item => item.ResidualPredicateCount)
                        + Math.Max(1, plan.ResidualPredicateCount));
            }

            plans.Add(plan);
        }

        if (plans.Count == 1)
        {
            return plans[0];
        }

        var estimatedCount = Math.Min(
            _rows.Count,
            plans.Sum(static plan => plan.EstimatedCount));
        var estimatedCost = plans.Sum(static plan => plan.EstimatedCost)
            + plans.Sum(static plan => plan.EstimatedCount) * SearchQueryCostModel.HashCandidateCost;
        return SearchQueryPlan.Union(
            plans,
            estimatedCount,
            estimatedCost,
            plans.Sum(static plan => plan.ResidualPredicateCount));
    }

    private Dictionary<string, CombinedRangeCandidate> FindBestCombinedRanges(
        QueryStructure structure)
    {
        var bestByPath = new Dictionary<string, CombinedRangeCandidate>(StringComparer.Ordinal);
        var terms = structure.Terms;
        if (structure.RangePairs is { } pairs)
        {
            foreach (var pair in pairs)
            {
                AddRange(pair.LeftIndex, pair.RightIndex);
            }

            return bestByPath;
        }

        // Very large conjunctions keep the uncached pairing path rather than retaining
        // a quadratic array of pairs for the lifetime of the expression.
        for (var leftIndex = 0; leftIndex < terms.Count; leftIndex++)
        {
            for (var rightIndex = leftIndex + 1; rightIndex < terms.Count; rightIndex++)
            {
                AddRange(leftIndex, rightIndex);
            }
        }

        return bestByPath;

        void AddRange(int leftIndex, int rightIndex)
        {
            if (!TryCreateCombinedRangeAccessPath(
                    terms[leftIndex], terms[rightIndex], out var path, out var accessPath))
            {
                return;
            }

            var candidate = new CombinedRangeCandidate(accessPath, leftIndex, rightIndex);
            if (!bestByPath.TryGetValue(path, out var current)
                || candidate.AccessPath.EstimatedCount < current.AccessPath.EstimatedCount)
            {
                bestByPath[path] = candidate;
            }
        }
    }

    // Cache syntax only, never results, bound values, index instances or cardinalities.
    // The weak key allows expressions and their closures to be collected together.
    internal static object GetQueryStructureIdentity(Expression expression) => GetQueryStructure(expression);

    private static QueryStructure GetQueryStructure(Expression expression)
        => QueryStructures.GetValue(expression, static candidate =>
        {
            candidate = StripConvert(candidate);
            var nodeType = candidate.NodeType;
            var terms = new List<Expression>();
            Flatten(candidate, nodeType, terms);
            if (nodeType != ExpressionType.AndAlso)
            {
                return new QueryStructure(terms.ToArray(), []);
            }

            const int maximumCachedTerms = 64;
            if (terms.Count > maximumCachedTerms)
            {
                return new QueryStructure(terms.ToArray(), null);
            }

            var ranges = terms.Select(static term => ReadRangeShape(term)).ToArray();
            var pairs = new List<RangePair>();
            for (var left = 0; left < ranges.Length; left++)
            {
                if (ranges[left] is not { } leftRange)
                {
                    continue;
                }

                for (var right = left + 1; right < ranges.Length; right++)
                {
                    if (ranges[right] is { } rightRange
                        && leftRange.IsLower != rightRange.IsLower
                        && string.Equals(leftRange.Path, rightRange.Path, StringComparison.Ordinal))
                    {
                        pairs.Add(new RangePair(left, right));
                    }
                }
            }

            return new QueryStructure(terms.ToArray(), pairs.ToArray());
        });

    private static RangeShape? ReadRangeShape(Expression expression)
    {
        if (StripConvert(expression) is not BinaryExpression binary
            || !TryMapRangeOperator(binary.NodeType, out var comparison))
        {
            return null;
        }

        if (TryReadMemberPath(binary.Left, out var path))
        {
            return new RangeShape(path, IsLowerBound(comparison));
        }

        return TryReadMemberPath(binary.Right, out path)
            ? new RangeShape(path, IsLowerBound(Reverse(comparison)))
            : null;
    }

    private SearchIndexAccessPath? TryCreateAccessPath(Expression expression)
    {
        expression = StripConvert(expression);
        if (expression is BinaryExpression binary)
        {
            var comparisonOperator = binary.NodeType switch
            {
                ExpressionType.Equal => SearchComparisonOperator.Equal,
                ExpressionType.GreaterThan => SearchComparisonOperator.GreaterThan,
                ExpressionType.GreaterThanOrEqual => SearchComparisonOperator.GreaterThanOrEqual,
                ExpressionType.LessThan => SearchComparisonOperator.LessThan,
                ExpressionType.LessThanOrEqual => SearchComparisonOperator.LessThanOrEqual,
                _ => (SearchComparisonOperator?)null
            };
            return comparisonOperator.HasValue
                ? TryCreateComparisonAccessPath(binary.Left, binary.Right, comparisonOperator.Value)
                : null;
        }

        if (expression is MethodCallExpression call)
        {
            return TryCreateMethodAccessPath(call);
        }

        if (expression is MemberExpression member && member.Type == typeof(bool))
        {
            return TryCreateConditionAccessPath(
                ReadMemberPath(member),
                SearchComparisonOperator.Equal,
                true);
        }

        if (expression is UnaryExpression { NodeType: ExpressionType.Not } not
            && StripConvert(not.Operand) is MemberExpression boolMember
            && boolMember.Type == typeof(bool))
        {
            return TryCreateConditionAccessPath(
                ReadMemberPath(boolMember),
                SearchComparisonOperator.Equal,
                false);
        }

        return null;
    }

    private SearchIndexAccessPath? TryCreateComparisonAccessPath(
        Expression left,
        Expression right,
        SearchComparisonOperator comparisonOperator)
    {
        if (TryReadMemberPath(left, out var path)
            && TryEvaluate(right, out var rightValue))
        {
            return TryCreateConditionAccessPath(path, comparisonOperator, rightValue);
        }

        if (!TryReadMemberPath(right, out path)
            || !TryEvaluate(left, out var leftValue))
        {
            return null;
        }

        return TryCreateConditionAccessPath(path, Reverse(comparisonOperator), leftValue);
    }

    private SearchIndexAccessPath? TryCreateMethodAccessPath(MethodCallExpression call)
    {
        return TryReadOrdinalStringSearch(
                call,
                out var path,
                out var comparisonOperator,
                out var searchText)
            ? TryCreateConditionAccessPath(path, comparisonOperator, searchText)
            : null;
    }

    private SearchIndexAccessPath? TryCreateConditionAccessPath(
        string? path,
        SearchComparisonOperator comparisonOperator,
        object? value)
    {
        value = NormalizeValue(value);
        if (value is null
            || string.IsNullOrWhiteSpace(path)
            || !_indexes.TryGetValue(path, out var index)
            || !index.TryNormalizeValue(value, out value))
        {
            return null;
        }

        var estimate = index.EstimateCount(comparisonOperator, value);
        if (!estimate.HasValue)
        {
            return null;
        }

        return new SearchIndexAccessPath(
            path,
            comparisonOperator,
            $"{comparisonOperator} index on {path} for {SearchIndexAccessPath.FormatValue(value)}",
            estimate.Value,
            EstimateIndexExecutionCost(comparisonOperator, estimate.Value),
            keys => keys is not null && index.TryIntersect(keys, _rows.Count, comparisonOperator, value)
                ? keys : index.Search(comparisonOperator, value));
    }

    private bool TryCreateCombinedRangeAccessPath(
        Expression left,
        Expression right,
        out string path,
        out SearchIndexAccessPath accessPath)
    {
        accessPath = null!;
        if (!TryCreateCombinedRange(left, right, out path, out var query)
            || !_indexes.TryGetValue(path, out var index)
            || !index.TryNormalizeValue(query.LowerBound!, out var lower)
            || !index.TryNormalizeValue(query.UpperBound!, out var upper))
        {
            return false;
        }

        query = query with { LowerBound = lower, UpperBound = upper };
        var estimate = index.EstimateRange(query);
        if (!estimate.HasValue)
        {
            return false;
        }

        accessPath = new SearchIndexAccessPath(
            path,
            SearchComparisonOperator.GreaterThanOrEqual,
            $"Bounded range index on {path}: {FormatRange(query)}",
            estimate.Value,
            EstimateIndexExecutionCost(SearchComparisonOperator.GreaterThanOrEqual, estimate.Value),
            keys => keys is not null && index.TryIntersect(keys, _rows.Count, query)
                ? keys : index.SearchRange(query),
            coveredPredicateCount: 2);
        return true;
    }

    private static bool TryCreateCombinedRange(
        Expression left,
        Expression right,
        out string path,
        out ObjectRangeQuery query)
    {
        path = string.Empty;
        query = default;
        if (!TryReadRangeCondition(left, out var leftPath, out var leftOperator, out var leftValue)
            || !TryReadRangeCondition(right, out var rightPath, out var rightOperator, out var rightValue)
            || !string.Equals(leftPath, rightPath, StringComparison.Ordinal))
        {
            return false;
        }

        var leftIsLower = IsLowerBound(leftOperator);
        var rightIsLower = IsLowerBound(rightOperator);
        if (leftIsLower == rightIsLower)
        {
            return false;
        }

        var lowerOperator = leftIsLower ? leftOperator : rightOperator;
        var upperOperator = leftIsLower ? rightOperator : leftOperator;
        var lowerValue = NormalizeValue(leftIsLower ? leftValue : rightValue);
        var upperValue = NormalizeValue(leftIsLower ? rightValue : leftValue);
        if (lowerValue is null || upperValue is null)
        {
            return false;
        }

        path = leftPath;
        query = new ObjectRangeQuery(
            HasLowerBound: true,
            lowerValue,
            IncludeLowerBound: lowerOperator is SearchComparisonOperator.GreaterThanOrEqual,
            HasUpperBound: true,
            upperValue,
            IncludeUpperBound: upperOperator is SearchComparisonOperator.LessThanOrEqual);
        return true;
    }

    private static bool TryReadRangeCondition(
        Expression expression,
        out string path,
        out SearchComparisonOperator comparisonOperator,
        out object? value)
    {
        path = string.Empty;
        comparisonOperator = default;
        value = null;
        expression = StripConvert(expression);
        if (expression is not BinaryExpression binary
            || !TryMapRangeOperator(binary.NodeType, out comparisonOperator))
        {
            return false;
        }

        if (TryReadMemberPath(binary.Left, out path))
        {
            return TryEvaluate(binary.Right, out value);
        }

        if (!TryReadMemberPath(binary.Right, out path))
        {
            return false;
        }

        comparisonOperator = Reverse(comparisonOperator);
        return TryEvaluate(binary.Left, out value);
    }

    private static bool TryReadOrdinalStringSearch(
        MethodCallExpression call,
        out string path,
        out SearchComparisonOperator comparisonOperator,
        out string searchText)
    {
        path = string.Empty;
        comparisonOperator = default;
        searchText = string.Empty;
        if (call.Method.DeclaringType != typeof(string)
            || call.Object is null
            || !TryReadMemberPath(call.Object, out path))
        {
            return false;
        }

        comparisonOperator = call.Method.Name switch
        {
            nameof(string.StartsWith) => SearchComparisonOperator.StartsWith,
            nameof(string.EndsWith) => SearchComparisonOperator.EndsWith,
            nameof(string.Contains) => SearchComparisonOperator.Contains,
            _ => default
        };
        if (call.Method.Name is not nameof(string.StartsWith)
            and not nameof(string.EndsWith)
            and not nameof(string.Contains))
        {
            return false;
        }

        if (call.Arguments.Count == 1)
        {
            if (comparisonOperator is not SearchComparisonOperator.Contains
                || !TryEvaluate(call.Arguments[0], out var argument)
                || argument is not string ordinalContainsText)
            {
                return false;
            }

            searchText = ordinalContainsText;
            return true;
        }

        if (call.Arguments.Count != 2
            || !TryEvaluate(call.Arguments[1], out var comparison)
            || comparison is not StringComparison.Ordinal
            || !TryEvaluate(call.Arguments[0], out var searchValue)
            || searchValue is not string ordinalText)
        {
            return false;
        }

        searchText = ordinalText;
        return true;
    }

    private static void Flatten(
        Expression expression,
        ExpressionType nodeType,
        ICollection<Expression> output)
    {
        expression = StripConvert(expression);
        if (expression is BinaryExpression binary && binary.NodeType == nodeType)
        {
            Flatten(binary.Left, nodeType, output);
            Flatten(binary.Right, nodeType, output);
            return;
        }

        output.Add(expression);
    }

    private static bool TryMapRangeOperator(
        ExpressionType nodeType,
        out SearchComparisonOperator comparisonOperator)
    {
        comparisonOperator = nodeType switch
        {
            ExpressionType.GreaterThan => SearchComparisonOperator.GreaterThan,
            ExpressionType.GreaterThanOrEqual => SearchComparisonOperator.GreaterThanOrEqual,
            ExpressionType.LessThan => SearchComparisonOperator.LessThan,
            ExpressionType.LessThanOrEqual => SearchComparisonOperator.LessThanOrEqual,
            _ => default
        };
        return nodeType is ExpressionType.GreaterThan
            or ExpressionType.GreaterThanOrEqual
            or ExpressionType.LessThan
            or ExpressionType.LessThanOrEqual;
    }

    private static bool IsLowerBound(SearchComparisonOperator comparisonOperator)
        => comparisonOperator is SearchComparisonOperator.GreaterThan
            or SearchComparisonOperator.GreaterThanOrEqual;

    private static SearchComparisonOperator Reverse(SearchComparisonOperator comparisonOperator)
        => comparisonOperator switch
        {
            SearchComparisonOperator.GreaterThan => SearchComparisonOperator.LessThan,
            SearchComparisonOperator.GreaterThanOrEqual => SearchComparisonOperator.LessThanOrEqual,
            SearchComparisonOperator.LessThan => SearchComparisonOperator.GreaterThan,
            SearchComparisonOperator.LessThanOrEqual => SearchComparisonOperator.GreaterThanOrEqual,
            _ => comparisonOperator
        };

    private static string? ReadMemberPath(Expression expression)
        => TryReadMemberPath(expression, out var path) ? path : null;

    private static bool TryReadMemberPath(Expression expression, out string path)
    {
        var memberPath = MemberPaths.GetValue(expression, static candidate => ReadMemberPathCore(candidate));
        path = memberPath.Path;
        return path.Length != 0;
    }

    private static MemberPath ReadMemberPathCore(Expression expression)
    {
        // A conversion of an indexed member can change its comparison semantics.
        // Let the compiled predicate scan when the index cannot represent that expression.
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion
            && conversion.Method is null
            && ExactNumericConversion.IsOrderPreserving(conversion.Operand.Type, conversion.Type))
        {
            expression = conversion.Operand;
        }
        var parts = new Stack<string>();
        while (expression is MemberExpression member)
        {
            parts.Push(member.Member.Name);
            if (member.Expression is null)
            {
                return new MemberPath(string.Empty);
            }

            expression = member.Expression;
        }

        if (expression is not ParameterExpression || parts.Count == 0)
        {
            return new MemberPath(string.Empty);
        }

        return new MemberPath(string.Join(".", parts));
    }

    private static bool TryEvaluate(Expression expression, out object? value)
    {
        // Preserve numeric promotion and checked conversion on captured constants.
        if (expression is ConstantExpression constant)
        {
            value = constant.Value;
            return true;
        }

        if (expression is MemberExpression member)
            return TryEvaluateMember(member, out value);

        // A row-dependent expression cannot be a captured constant. Do not
        // compile an unbound lambda or cache the value of a mutable closure.
        if (ParameterDetector.ContainsParameter(expression))
        {
            value = null;
            return false;
        }

        try
        {
            var evaluator = ConstantEvaluators.GetValue(expression, static candidate =>
            {
                var boxed = Expression.Convert(candidate, typeof(object));
                return Expression.Lambda<Func<object?>>(boxed)
                    .Compile(preferInterpretation: !RuntimeFeature.IsDynamicCodeSupported);
            });
            value = evaluator();
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or NullReferenceException)
        {
            value = null;
            return false;
        }
    }

    private sealed class ParameterDetector : ExpressionVisitor
    {
        private bool _found;
        private static readonly ConditionalWeakTable<Expression, ParameterDetector> Cache = new();

        public static bool ContainsParameter(Expression expression) => Cache.GetValue(expression, static candidate =>
        {
            var detector = new ParameterDetector();
            detector.Visit(candidate);
            return detector;
        })._found;

        public override Expression? Visit(Expression? node)
        {
            if (_found || node is null) return node;
            if (node is ParameterExpression) { _found = true; return node; }
            return base.Visit(node);
        }
    }

    private static bool TryEvaluateMember(MemberExpression member, out object? value)
    {
        object? instance = null;
        if (member.Expression is not null
            && (!TryEvaluate(member.Expression, out instance) || instance is null))
        {
            value = null;
            return false;
        }

        value = member.Member switch
        {
            FieldInfo field => field.GetValue(instance),
            PropertyInfo property when property.GetIndexParameters().Length == 0
                => property.GetValue(instance),
            _ => null
        };
        return member.Member is FieldInfo
            || member.Member is PropertyInfo propertyInfo
                && propertyInfo.GetIndexParameters().Length == 0;
    }

    private static Expression StripConvert(Expression expression)
    {
        while (expression is UnaryExpression unary
               && unary.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked)
        {
            expression = unary.Operand;
        }

        return expression;
    }

    private static object? NormalizeValue(object? value)
    {
        if (value is null)
        {
            return null;
        }

        var type = value.GetType();
        return type.IsEnum ? Convert.ChangeType(value, Enum.GetUnderlyingType(type)) : value;
    }

    private static byte[] ComputeSchemaFingerprint(
        Type indexedType,
        IReadOnlyList<SearchIndexDefinition> definitions)
    {
        var builder = new StringBuilder(indexedType.AssemblyQualifiedName ?? indexedType.FullName);
        foreach (var definition in definitions)
        {
            builder.Append('\n')
                .Append(definition.Path)
                .Append('|')
                .Append(definition.ValueType.AssemblyQualifiedName)
                .Append('|')
                .Append((int)definition.Mode);
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
    }

    private static double EstimateIndexExecutionCost(
        SearchComparisonOperator comparisonOperator,
        int estimatedCount)
    {
        var startupCost = comparisonOperator switch
        {
            SearchComparisonOperator.Equal => 1d,
            SearchComparisonOperator.StartsWith or SearchComparisonOperator.EndsWith => 8d,
            SearchComparisonOperator.Contains => 32d,
            _ => 12d
        };
        var candidateCost = comparisonOperator is SearchComparisonOperator.Contains ? 2d : 1d;
        return startupCost + estimatedCount * candidateCost;
    }

    private static string FormatRange(ObjectRangeQuery query)
    {
        var lower = query.IncludeLowerBound ? '[' : '(';
        var upper = query.IncludeUpperBound ? ']' : ')';
        return $"{lower}{SearchIndexAccessPath.FormatValue(query.LowerBound)}, "
            + $"{SearchIndexAccessPath.FormatValue(query.UpperBound)}{upper}";
    }

    private void RemoveCore(string physicalKey)
    {
        if (!_rows.TryGetValue(physicalKey, out var values))
        {
            return;
        }

        for (var index = 0; index < _definitions.Count; index++)
        {
            var value = values.Get(index);
            if (value is not null)
            {
                _indexesByDefinition[index].Remove(value, physicalKey);
            }
        }

        if (!_rows.Remove(physicalKey))
            throw new InvalidOperationException("The index repository failed to remove an existing row.");
    }

    private void ClearCore()
    {
        _rows.Clear();
        foreach (var index in _indexes.Values)
        {
            index.Clear();
        }
    }

    private void CompleteBulkLoad()
    {
        ThrowIfDisposed();
        _lock.EnterWriteLock();
        try
        {
            Exception? completionException = null;
            foreach (var index in _indexes.Values)
            {
                try
                {
                    index.CompleteBulkLoad();
                }
                catch (Exception exception)
                {
                    completionException ??= exception;
                }
            }

            if (completionException is not null)
            {
                ExceptionDispatchInfo.Capture(completionException).Throw();
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(_disposed != 0, this);

    private sealed record CombinedRangeCandidate(
        SearchIndexAccessPath AccessPath,
        int LeftIndex,
        int RightIndex);

    private sealed record QueryStructure(IReadOnlyList<Expression> Terms, RangePair[]? RangePairs);

    private readonly record struct RangePair(int LeftIndex, int RightIndex);

    private sealed record RangeShape(string Path, bool IsLower);

    private sealed record MemberPath(string Path);

    private sealed class BulkLoadScope(SearchIndexStore<TContract> owner) : IDisposable
    {
        private SearchIndexStore<TContract>? _owner = owner;

        public void Dispose()
            => Interlocked.Exchange(ref _owner, null)?.CompleteBulkLoad();
    }
}
