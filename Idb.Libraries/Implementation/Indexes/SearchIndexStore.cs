// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Globalization;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Queries;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Engine.Storage.Memory;

namespace InterfaceDB.Engine.Indexes;

internal sealed partial class SearchIndexStore<TContract> : IDisposable
    where TContract : class
{
    private static readonly ConditionalWeakTable<Expression, QueryStructure> QueryStructures = new();
    private readonly IReadOnlyList<SearchIndexDefinition> _definitions;
    private readonly Dictionary<string, IPropertyIndex> _indexes;
    private readonly HashSet<string>? _protectedPaths;
    private readonly IPropertyIndex[] _indexesByDefinition;
    private readonly Type[] _valueTypes;
    private readonly byte[] _schemaFingerprint;
    private readonly ReaderWriterLockSlim _lock = new();
    private readonly SearchQueryPlannerOptions _plannerOptions;
    private readonly IIndexStatistics? _statistics;
    // One owner and one lock for the resident rows and their property postings.
    private readonly IIndexRepository<SearchScalarRow> _rows;
    private int _disposed;

    public SearchIndexStore(SearchQueryPlannerOptions? plannerOptions = null, SearchIndexServices? services = null)
        : this(plannerOptions, SearchIndexDiscovery.Discover(typeof(TContract)), services) { }

    internal SearchIndexStore(SearchQueryPlannerOptions? plannerOptions, IReadOnlyList<SearchIndexDefinition> definitions,
        SearchIndexServices? services = null)
    {
        services ??= SearchIndexServices.Default;
        _plannerOptions = plannerOptions ?? SearchQueryPlannerOptions.MetadataOnly;
        _definitions = definitions;
        _orderFactory = services.OrderedFactory;
        _statistics = services.Statistics;
        if (definitions.Any(d => d.Protected))
            _protectedPaths = definitions.Where(d => d.Protected).Select(d => d.Path).ToHashSet(StringComparer.Ordinal);
        _valueTypes = _definitions.Select(static definition => definition.ValueType).ToArray();
        if (definitions.Any(d => d.StoreProjection))
        {
            _columns = new SearchColumn?[_definitions.Count];
            _catalogTypes = _definitions.Select(d => CompressedIndexDocument.Applies(d) ? typeof(CompressedIndexDocument) :
                d.StoreProjection ? typeof(SearchDocument) : d.ValueType).ToArray();
        }
        _indexesByDefinition = new IPropertyIndex[_definitions.Count];
        _indexes = new Dictionary<string, IPropertyIndex>(_definitions.Count, StringComparer.Ordinal);
        try
        {
            for (var index = 0; index < _definitions.Count; index++)
            {
                var definition = _definitions[index];
                if (definition.StoreProjection)
                    _columns![index] = new SearchColumn(typeof(TContract), definition, index, services);
                var propertyIndex = services.Properties.Create(definition.ValueType, (IndexFeatures)(definition.Mode & SearchIndexMode.All))
                    ?? throw new InvalidOperationException("The index factory returned no index.");
                _indexesByDefinition[index] = propertyIndex;
                _indexes[definition.Path] = propertyIndex;
            }
            _schemaFingerprint = DocumentSchema(ComputeSchemaFingerprint(typeof(TContract), _definitions));
            _rows = services.Repositories.CreateIndexRepository<SearchScalarRow>()
                ?? throw new InvalidOperationException("The index repository factory returned no repository.");
            if (_rows.Count != 0)
                throw new InvalidOperationException("Index repositories must start empty.");
        }
        catch
        {
            _rows?.Dispose();
            if (_columns is not null) foreach (var column in _columns) column?.Dispose();
            foreach (var index in _indexesByDefinition)
                index?.Dispose();
            _lock.Dispose();
            throw;
        }
    }

    public bool HasIndexes => _indexes.Count > 0;

    internal IReadOnlyList<Type> ValueTypes => _valueTypes;

    internal ReadOnlyMemory<byte> SchemaFingerprint => _schemaFingerprint;

    public int IndexedObjectCount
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
            ClearOrders();
            _rows.Dispose();
            if (_columns is not null) foreach (var column in _columns) column?.Dispose();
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

    public void Upsert(string physicalKey, TContract entity) => UpsertProjected(physicalKey, entity, default);

    public void UpsertProjected(string physicalKey, TContract entity, CancellationToken token)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(entity);
        if (string.IsNullOrWhiteSpace(physicalKey) || !HasIndexes)
        {
            return;
        }

        UpsertOwnedValues(physicalKey, ExtractValues(entity, physicalKey, token));
    }

    public object?[] ExtractValues(TContract entity, string? physicalKey = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var values = new object?[_definitions.Count];
        for (var index = 0; index < _definitions.Count; index++)
        {
            values[index] = _columns?[index] is { } column ? ReadDocument(column, entity, physicalKey, token)
                : SearchScalarValues.NormalizeValue(_definitions[index].Getter(entity));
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
            ownedValues[index] = PrepareValue(index, values[index]);
        }

        UpsertOwnedValues(physicalKey, ownedValues);
    }

    // A trusted projection decoder relinquishes its newly allocated scalar array.
    // Never expose this path to callers that may retain or edit the array.
    public void UpsertDecodedValues(string physicalKey, object?[] values)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalKey);
        if (values.Length != _definitions.Count)
            throw new ArgumentException("Projected values do not match the index schema.", nameof(values));
        for (var i = 0; i < values.Length; i++) values[i] = PrepareValue(i, values[i]);
        UpsertOwnedValues(physicalKey, values);
    }

    public object?[] PrepareCapturedValues(object?[] values)
    {
        if (values.Length != _definitions.Count)
            throw new ArgumentException("Projected values do not match the index schema.", nameof(values));
        // Notifications may still need the original encoded scalars. Fork the array
        // only for slots transformed into a document or an underlying enum value.
        var prepared = values;
        for (var i = 0; i < values.Length; i++)
        {
            var value = PrepareValue(i, values[i]);
            if (ReferenceEquals(value, values[i])) continue;
            if (ReferenceEquals(prepared, values)) prepared = (object?[])values.Clone();
            prepared[i] = value;
        }
        return prepared;
    }

    internal void UpsertPrepared(string physicalKey, object?[] values)
    {
        ThrowIfDisposed();
        if (values.Length != _definitions.Count)
            throw new InvalidOperationException("Prepared values do not match the index schema.");
        if (HasIndexes) UpsertOwnedValues(physicalKey, values);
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
                if (_columns?[index] is { } column)
                {
                    var next = (SearchDocument)value!;
                    column.Replace(physicalKey, replacing ? previousValues.Document(index) : null, next);
                    value = next.Scalar;
                }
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

            var current = new SearchScalarRow(values);
            if (_orders is not null)
                foreach (var layout in _orders) layout.Publish(physicalKey, replacing, previousValues, current);
            _rows.Upsert(physicalKey, current);
            _rowVersion++;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public IReadOnlyDictionary<string, object?[]> GetValuesSnapshot()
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

    // Snapshot the immutable row handles only. All encoding and I/O happens after the lock.
    public KeyValuePair<string, SearchScalarRow>[] CaptureScalarRows()
    {
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            var rows = new KeyValuePair<string, SearchScalarRow>[_rows.Count];
            _rows.CopyTo(rows);
            return rows;
        }
        finally { _lock.ExitReadLock(); }
    }

    // Plan a bounded scalar projection before allocating a snapshot. A borrowed
    // posting belongs to the index and must never escape this read lock.

    public SearchScalarSelection SelectScalarRows(ReadOnlySpan<(int Slot, object Value)> exact)
    {
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            var selected = new SearchScalarSelection(_rows.Count, _rows.Count, -1, null);
            foreach (var (slot, value) in exact)
            {
                if ((_definitions[slot].Mode & SearchIndexMode.Exact) == 0) continue;
                var index = _indexesByDefinition[slot];
                if (!index.TryNormalizeValue(SearchScalarValues.NormalizeValue(value)!, out var normalized)) continue;
                var count = index.BorrowExact(normalized)?.Count ?? 0;
                if (count < selected.Count) selected = new(selected.Total, count, slot, normalized);
                if (count == 0) break;
            }
            return selected;
        }
        finally { _lock.ExitReadLock(); }
    }

    // The owner verifies the committed view again after consuming these immutable
    // handles. Only a change list may include keys that no longer have a row.
    public KeyValuePair<string, SearchScalarRow>[]? TryCaptureScalarRows(
        SearchScalarSelection selection, string[]? changes, CancellationToken token)
    {
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            token.ThrowIfCancellationRequested();
            if (_rows.Count != selection.Total) return null;
            if (changes is not null)
            {
                var delta = new KeyValuePair<string, SearchScalarRow>[changes.Length];
                for (int i = 0; i < changes.Length; i++)
                {
                    _rows.TryGetValue(changes[i], out var row);
                    delta[i] = new(changes[i], row);
                }
                return delta;
            }

            if (selection.Slot < 0)
            {
                var rows = new KeyValuePair<string, SearchScalarRow>[selection.Total];
                _rows.CopyTo(rows);
                return rows;
            }

            var keys = _indexesByDefinition[selection.Slot].BorrowExact(selection.Value!);
            if ((keys?.Count ?? 0) != selection.Count) return null;
            if (keys is null) return [];
            var matches = new KeyValuePair<string, SearchScalarRow>[selection.Count];
            int next = 0;
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested();
                if (!_rows.TryGetValue(key, out var row))
                    throw new InvalidDataException("Index posting has no corresponding stored values.");
                matches[next++] = new(key, row);
            }
            return matches;
        }
        finally { _lock.ExitReadLock(); }
    }

    public void ReadScalarRows(ReadOnlySpan<string> keys, Span<SearchScalarRow> destination)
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

    private HashSet<string>? EvaluateBoundedCore(Expression<Func<TContract, bool>> expression, int maximumEstimate)
    {
        var plan = BuildPlan(expression.Body);
        return plan.EstimatedCount > maximumEstimate ? null : plan.Execute();
    }

    public HashSet<string>? TryEvaluateBounded(Expression<Func<TContract, bool>> expression, int maximumEstimate)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            return EvaluateBoundedCore(expression, maximumEstimate);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    // The ordinal trie cannot evaluate a culture-sensitive string operation. Filter
    // the original indexed values instead. Never execute caller code under the lock.
    public HashSet<string>? TryFilterIndexedText(Expression<Func<TContract, bool>> predicate,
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
        KeyValuePair<string, SearchScalarRow>[]? rows = null;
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
                rows = ArrayPool<KeyValuePair<string, SearchScalarRow>>.Shared.Rent(total);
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
                ArrayPool<KeyValuePair<string, SearchScalarRow>>.Shared.Return(rows, clearArray: true);
        }

        // Include null candidates so the caller's expression controls null behavior.
        bool Matches(object? item) => item is not string value ||
            (prefix ? comparison.IsPrefix(value, text) : comparison.IsSuffix(value, text));
    }

    public SearchQueryPlanExplanation? ExplainIndexedText(Expression<Func<TContract, bool>> predicate)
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

    public SearchQueryPlanExplanation ExplainPlan(Expression<Func<TContract, bool>> expression)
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
        expression = SearchIndexExpressions.StripConvert(expression);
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
        var coveredTerms = AddCombinedRanges(structure, candidates);

        var explicitResidualCount = 0;
        for (var index = 0; index < terms.Count; index++)
        {
            if (coveredTerms?[index] == true)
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

        // Compact chosen paths into the sorted list. Each write is at or behind
        // the current position, so the unexamined candidates are untouched.
        var first = candidates[0];
        var selected = 1;
        var residualCount = explicitResidualCount + first.ResidualPredicateCount;
        var currentEstimate = first.EstimatedCount;
        var estimatedCost = first.EstimatedCost;
        var coveredCount = first.CoveredPredicateCount;
        var total = _rows.Count;
        for (var index = 1; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            residualCount += candidate.ResidualPredicateCount;
            if (currentEstimate < _plannerOptions.MinimumIntersectionCandidates || candidate.EstimatedCount >= total)
            {
                residualCount += candidate.CoveredPredicateCount;
                continue;
            }

            // Advice applies to a pair of leaves only. A union or a previous
            // intersection cannot be described by a single indexed property.
            var intersectionEstimate = _statistics is not null && selected == 1
                ? EstimatePair(_statistics, first, candidate, total)
                : SearchQueryCostModel.EstimateIntersectionCount(total, currentEstimate, candidate.EstimatedCount);
            if (!SearchQueryCostModel.ShouldIntersect(currentEstimate, candidate, _plannerOptions, intersectionEstimate))
            {
                residualCount += candidate.CoveredPredicateCount;
                continue;
            }

            candidates[selected++] = candidate;
            currentEstimate = intersectionEstimate;
            estimatedCost += candidate.EstimatedCost;
            coveredCount = checked(coveredCount + candidate.CoveredPredicateCount);
        }

        if (selected == 1) return first.WithResidualPredicates(residualCount);
        if (selected < candidates.Count) candidates.RemoveRange(selected, candidates.Count - selected);
        // Sorting guarantees that the first input is the smallest for every pair.
        estimatedCost += first.EstimatedCount * SearchQueryCostModel.HashCandidateCost * (selected - 1);
        return SearchQueryPlan.Intersection(candidates, currentEstimate, estimatedCost, coveredCount, residualCount);
    }

    private int EstimatePair(IIndexStatistics statistics, SearchQueryPlan left, SearchQueryPlan right, int total)
    {
        int a = left.EstimatedCount, b = right.EstimatedCount;
        if (left.Access is { } first && right.Access is { } second &&
            _protectedPaths?.Contains(first.PropertyPath) != true &&
            _protectedPaths?.Contains(second.PropertyPath) != true)
        {
            var pair = new IndexIntersection(typeof(TContract), first.PropertyPath, second.PropertyPath,
                total, a, b, Kind(first.ComparisonOperator), Kind(second.ComparisonOperator));
            // A hint can only influence cost. Never turn an estimate into an empty
            // result, a lookup limit or a replacement for the original predicate.
            if (statistics.EstimateIntersection(in pair) is { } hint &&
                hint >= Math.Max(0, a - (total - b)) && hint <= Math.Min(a, b))
                return hint;
        }
        return SearchQueryCostModel.EstimateIntersectionCount(total, a, b);

        static IndexPredicateKind Kind(SearchComparisonOperator op) => op switch
        {
            SearchComparisonOperator.Equal => IndexPredicateKind.Equality,
            SearchComparisonOperator.StartsWith => IndexPredicateKind.Prefix,
            SearchComparisonOperator.EndsWith => IndexPredicateKind.Suffix,
            SearchComparisonOperator.Contains => IndexPredicateKind.Contains,
            _ => IndexPredicateKind.Range
        };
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

    private bool[]? AddCombinedRanges(QueryStructure structure, List<SearchQueryPlan> candidates)
    {
        if (structure.RangeGroups.Length == 0) return null;

        var covered = new bool[structure.Terms.Count];
        foreach (var group in structure.RangeGroups)
        {
            if (!_indexes.TryGetValue(group.Path, out var index)) continue;

            var ordered = index as IPropertyIndexRangeOrder;
            var order = ordered?.RangeComparer;
            if (ordered is not null && order is null) continue;

            if (order is null && !group.HasBothSides) continue;

            var access = group.Terms.Count == 2 || order is not null
                ? PrepareTightestRange(group, index, order, covered)
                : PrepareProviderRange(group, index, covered);
            if (access is not null) candidates.Add(access.ToPlan());
        }

        return covered;
    }

    private SearchIndexAccessPath? PrepareTightestRange(
        RangeGroup group, IPropertyIndex index, System.Collections.IComparer? order, bool[] covered)
    {
        RangeBound lower = default, upper = default;
        var count = 0;
        foreach (var term in group.Terms)
        {
            if (!term.TryBind(index, out var bound)) continue;
            ref var current = ref (term.IsLower ? ref lower : ref upper);
            if (current.Value is null || bound.IsTighterThan(current, order!)) current = bound;
            covered[term.Index] = true;
            count++;
        }

        if (count >= 2)
        {
            var access = lower.Value is not null && upper.Value is not null
                ? CreateRangeAccessPath(group.Path, index, lower.ToQuery(upper), count)
                : CreateSingleBoundAccessPath(group.Path, index, lower.Value is null ? upper : lower, count);
            if (access is not null) return access;
        }

        // An unavailable bound or declined interval must leave the original terms plannable.
        foreach (var term in group.Terms) covered[term.Index] = false;
        return null;
    }

    private SearchIndexAccessPath? CreateSingleBoundAccessPath(
        string path, IPropertyIndex index, RangeBound bound, int count)
    {
        return CreateConditionAccessPath(path, index, bound.Term.Comparison, bound.Value, count);
    }

    // Providers with opaque normalized keys can still pick their most selective supported
    // interval. Compare only opposing bounds of this field and never cache their values.
    private SearchIndexAccessPath? PrepareProviderRange(RangeGroup group, IPropertyIndex index, bool[] covered)
    {
        var bounds = new RangeBound[group.Terms.Count];
        int lowerEnd = 0, upperStart = bounds.Length;
        foreach (var term in group.Terms)
        {
            if (!term.TryBind(index, out var bound)) continue;
            bounds[term.IsLower ? lowerEnd++ : --upperStart] = bound;
        }

        int? best = null;
        (int First, int Second) pair = default;
        ObjectRangeQuery interval = default;
        for (var i = 0; i < lowerEnd; i++)
        {
            for (var j = bounds.Length - 1; j >= upperStart; j--)
            {
                var query = bounds[i].ToQuery(bounds[j]);
                if (index.EstimateRange(query) is not { } estimate) continue;
                int lower = bounds[i].Term.Index, upper = bounds[j].Term.Index;
                var positions = lower < upper ? (lower, upper) : (upper, lower);
                // Preserve expression order when estimates tie, even for reversed comparisons.
                if (estimate > best || (estimate == best && positions.CompareTo(pair) >= 0)) continue;
                best = estimate;
                interval = query;
                pair = positions;
            }
        }

        if (best is null) return null;
        covered[pair.First] = covered[pair.Second] = true;
        return CreateRangeAccessPath(group.Path, index, interval, 2, best);
    }

    // Cache syntax only, never results, bound values, index instances or cardinalities.
    // The weak key allows expressions and their closures to be collected together.
    internal static object GetQueryStructureIdentity(Expression expression) => GetQueryStructure(expression);

    private static QueryStructure GetQueryStructure(Expression expression)
        => QueryStructures.GetValue(expression, static candidate =>
        {
            candidate = SearchIndexExpressions.StripConvert(candidate);
            var nodeType = candidate.NodeType;
            var terms = new List<Expression>();
            SearchIndexExpressions.Flatten(candidate, nodeType, terms);
            return new QueryStructure(terms.ToArray(), nodeType == ExpressionType.AndAlso ? GroupRanges(terms) : []);
        });

    private static RangeGroup[] GroupRanges(List<Expression> terms)
    {
        RangeGroup? first = null;
        Dictionary<string, RangeGroup>? byPath = null;
        for (var i = 0; i < terms.Count; i++)
        {
            if (!TryReadRangeTerm(terms[i], i, out var path, out var term)) continue;
            if (first is null)
            {
                first = new RangeGroup(path, term);
                continue;
            }
            if (path == first.Path)
            {
                first.Add(term);
                continue;
            }

            byPath ??= new(Math.Min(terms.Count / 2, 64), StringComparer.Ordinal) { [first.Path] = first };
            if (byPath.TryGetValue(path, out var group)) group.Add(term);
            else byPath.Add(path, new RangeGroup(path, term));
        }

        if (byPath is null) return first is { Terms.Count: > 1 } ? [first] : [];
        return byPath.Values.Where(static group => group.Terms.Count > 1).ToArray();
    }

    private static bool TryReadRangeTerm(Expression expression, int index, out string path, out RangeTerm term)
    {
        path = string.Empty;
        term = default;
        if (SearchIndexExpressions.StripConvert(expression) is not BinaryExpression binary
            || !SearchIndexExpressions.TryMapRangeOperator(binary.NodeType, out var comparison)) return false;

        var operand = binary.Right;
        if (!SearchIndexExpressions.TryReadMemberPath(binary.Left, out path))
        {
            if (!SearchIndexExpressions.TryReadMemberPath(binary.Right, out path)) return false;
            comparison = SearchIndexExpressions.Reverse(comparison);
            operand = binary.Left;
        }

        term = new RangeTerm(index, operand, comparison);
        return true;
    }

    private SearchIndexAccessPath? TryCreateAccessPath(Expression expression)
    {
        expression = SearchIndexExpressions.StripConvert(expression);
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
                SearchIndexExpressions.ReadMemberPath(member),
                SearchComparisonOperator.Equal,
                true);
        }

        if (expression is UnaryExpression { NodeType: ExpressionType.Not } not
            && SearchIndexExpressions.StripConvert(not.Operand) is MemberExpression boolMember
            && boolMember.Type == typeof(bool))
        {
            return TryCreateConditionAccessPath(
                SearchIndexExpressions.ReadMemberPath(boolMember),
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
        if (SearchIndexExpressions.TryReadMemberPath(left, out var path)
            && SearchIndexExpressions.TryReadConstant(right, out var rightValue))
        {
            return TryCreateConditionAccessPath(path, comparisonOperator, rightValue);
        }

        if (!SearchIndexExpressions.TryReadMemberPath(right, out path)
            || !SearchIndexExpressions.TryReadConstant(left, out var leftValue))
        {
            return null;
        }

        return TryCreateConditionAccessPath(path, SearchIndexExpressions.Reverse(comparisonOperator), leftValue);
    }

    private SearchIndexAccessPath? TryCreateMethodAccessPath(MethodCallExpression call)
    {
        return SearchIndexExpressions.TryReadOrdinalStringSearch(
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
        value = SearchScalarValues.NormalizeValue(value);
        if (value is null
            || string.IsNullOrWhiteSpace(path)
            || !_indexes.TryGetValue(path, out var index)
            || !index.TryNormalizeValue(value, out value))
        {
            return null;
        }

        return CreateConditionAccessPath(path, index, comparisonOperator, value, 1);
    }

    private SearchIndexAccessPath? CreateConditionAccessPath(
        string path, IPropertyIndex index, SearchComparisonOperator comparisonOperator, object value, int coveredPredicateCount)
    {
        var prepared = (index as IPropertyIndexAccessPlanner)?.PrepareCondition(comparisonOperator, value, _rows.Count)
            ?? PrepareCondition(index, comparisonOperator, value);
        if (prepared is not { } access) return null;

        return new SearchIndexAccessPath(
            path,
            comparisonOperator,
            $"{comparisonOperator} index on {path} for {(_protectedPaths?.Contains(path) == true ? "[protected]" : SearchIndexAccessPath.FormatValue(value))}",
            access.Count,
            EstimateIndexExecutionCost(comparisonOperator, access.Count),
            access.Execute,
            coveredPredicateCount);
    }

    private PreparedIndexAccess? PrepareCondition(IPropertyIndex index, SearchComparisonOperator comparison, object value)
    {
        var estimate = index.EstimateCount(comparison, value);
        if (!estimate.HasValue) return null;
        return new(estimate.Value, keys => keys is not null && index.TryIntersect(keys, _rows.Count, comparison, value)
            ? keys : index.Search(comparison, value));
    }

    private SearchIndexAccessPath? CreateRangeAccessPath(
        string path, IPropertyIndex index, ObjectRangeQuery query, int coveredPredicateCount, int? estimate = null)
    {
        var prepared = (index as IPropertyIndexAccessPlanner)?.PrepareRange(query, _rows.Count)
            ?? PrepareRange(index, query, estimate);
        if (prepared is not { } access) return null;

        return new SearchIndexAccessPath(
            path,
            SearchComparisonOperator.GreaterThanOrEqual,
            $"Bounded range index on {path}: {(_protectedPaths?.Contains(path) == true ? "[protected]" : FormatRange(query))}",
            access.Count,
            EstimateIndexExecutionCost(SearchComparisonOperator.GreaterThanOrEqual, access.Count),
            access.Execute,
            coveredPredicateCount);
    }

    private PreparedIndexAccess? PrepareRange(IPropertyIndex index, ObjectRangeQuery query, int? estimate)
    {
        estimate ??= index.EstimateRange(query);
        if (!estimate.HasValue) return null;
        return new(estimate.Value, keys => keys is not null && index.TryIntersect(keys, _rows.Count, query)
            ? keys : index.SearchRange(query));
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
            if (definition.Protected) builder.Append("|protected/1");
            if (definition.Encoded) builder.Append("|encoded/1");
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
            _columns?[index]?.Replace(physicalKey, values.Document(index), null);
            var value = values.Get(index);
            if (value is not null)
            {
                _indexesByDefinition[index].Remove(value, physicalKey);
            }
        }

        if (_orders is not null)
            foreach (var layout in _orders) layout.Index.Remove(layout.Entry(physicalKey, values));
        if (!_rows.Remove(physicalKey))
            throw new InvalidOperationException("The index repository failed to remove an existing row.");
        _rowVersion++;
    }

    private void ClearCore()
    {
        ClearOrders();
        _rows.Clear();
        _rowVersion++;
        if (_columns is not null) foreach (var column in _columns) column?.Clear();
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

    private sealed record QueryStructure(IReadOnlyList<Expression> Terms, RangeGroup[] RangeGroups);

    // Built once inside GetQueryStructure and read only after publication.
    private sealed class RangeGroup(string path, RangeTerm first)
    {
        public string Path { get; } = path;
        public List<RangeTerm> Terms { get; } = new(2) { first };
        public bool HasBothSides { get; private set; }

        public void Add(RangeTerm term)
        {
            HasBothSides |= term.IsLower != Terms[0].IsLower;
            Terms.Add(term);
        }
    }

    private readonly record struct RangeTerm(int Index, Expression Operand, SearchComparisonOperator Comparison)
    {
        public bool IsLower => SearchIndexExpressions.IsLowerBound(Comparison);
        public bool Inclusive => Comparison is SearchComparisonOperator.GreaterThanOrEqual or SearchComparisonOperator.LessThanOrEqual;

        public bool TryBind(IPropertyIndex index, out RangeBound bound)
        {
            if (SearchIndexExpressions.TryReadConstant(Operand, out var raw) && SearchScalarValues.NormalizeValue(raw) is { } value
                && index.TryNormalizeValue(value, out var normalized))
            {
                bound = new RangeBound(this, normalized);
                return true;
            }

            bound = default;
            return false;
        }
    }

    private readonly record struct RangeBound(RangeTerm Term, object Value)
    {
        public bool IsTighterThan(RangeBound current, System.Collections.IComparer order)
        {
            var comparison = order.Compare(Value, current.Value);
            if (comparison == 0) return !Term.Inclusive && current.Term.Inclusive;
            return Term.IsLower ? comparison > 0 : comparison < 0;
        }

        public ObjectRangeQuery ToQuery(RangeBound upper)
            => new(true, Value, Term.Inclusive, true, upper.Value, upper.Term.Inclusive);
    }

    private sealed class BulkLoadScope(SearchIndexStore<TContract> owner) : IDisposable
    {
        private SearchIndexStore<TContract>? _owner = owner;

        public void Dispose()
            => Interlocked.Exchange(ref _owner, null)?.CompleteBulkLoad();
    }
}
