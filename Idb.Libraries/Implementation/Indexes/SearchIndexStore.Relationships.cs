// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Relationships;

namespace InterfaceDB.Engine.Indexes;

internal sealed partial class SearchIndexStore<TContract>
{
    public int ExactSlot(string path, Type type)
    {
        for (var i = 0; i < _definitions.Count; i++)
            if (_definitions[i].Path == path && _definitions[i].ValueType == type
                && (_definitions[i].Mode & SearchIndexMode.Exact) != 0) return i;
        return -1;
    }

    // Obtain owned candidates from the most selective exact index, then test the other
    // criteria in place. Do not clone a large, cross-owner posting list to filter it later.
    public RelationshipFilter SelectForRelationship(Expression<Func<TContract, bool>>? predicate,
        OwnershipCheck[] scope, RelationshipOptions limits, CancellationToken token)
    {
        var tests = new List<(int Slot, object Value)>();
        foreach (var rule in scope)
        {
            var slot = ExactSlot(rule.Field.Path, typeof(string));
            if (slot < 0) return new(null, false);
            tests.Add((slot, rule.Value));
        }
        if (predicate is not null) AddExact(predicate.Body);
        var usesPredicate = tests.Count > scope.Length;
        if (tests.Count == 0)
        {
            // Range/OR plans can allocate intermediates as large as the store.
            // A larger store can still be probed by the opposite end of a selective link.
            if (predicate is null || IndexedObjectCount > limits.MaximumCandidates)
                return new(null, false);
            var keys = TryEvaluate(predicate);
            if (keys is not null)
            {
                var budget = new RelationshipBudget(limits);
                foreach (var key in keys)
                {
                    token.ThrowIfCancellationRequested();
                    budget.Add(key);
                }
            }
            return new(keys, keys is not null);
        }

        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            HashSet<string>? smallest = null;
            foreach (var test in tests)
            {
                var posted = _indexesByDefinition[test.Slot].BorrowExact(test.Value);
                if (posted is null) return new([], usesPredicate);
                if (smallest is null || posted.Count < smallest.Count) smallest = posted;
            }
            if (tests.Count == 1)
                return new(null, usesPredicate,
                    tests[0].Slot, tests[0].Value, smallest!.Count);
            var selected = new HashSet<string>(StringComparer.Ordinal);
            var budget = new RelationshipBudget(limits);
            foreach (var key in smallest!)
            {
                token.ThrowIfCancellationRequested();
                if (tests.Count > 1)
                {
                    if (!_rows.TryGetValue(key, out var values))
                        throw new InvalidDataException("Index posting has no corresponding stored values.");
                    var keep = true;
                    foreach (var (slot, value) in tests)
                        if (!Equals(values.Get(slot), value)) { keep = false; break; }
                    if (!keep) continue;
                }
                budget.Add(key);
                selected.Add(key);
            }
            return new(selected, usesPredicate);
        }
        finally { _lock.ExitReadLock(); }

        void AddExact(Expression expression)
        {
            if (expression is BinaryExpression { NodeType: ExpressionType.AndAlso } and)
            {
                AddExact(and.Left);
                AddExact(and.Right);
            }
            else if (expression is BinaryExpression { NodeType: ExpressionType.Equal } equal)
            {
                if (!TryAdd(equal.Left, equal.Right)) TryAdd(equal.Right, equal.Left);
            }
            else if (expression is MemberExpression { Type: var type } flag && type == typeof(bool))
                TryAdd(flag, Expression.Constant(true));
            else if (expression is UnaryExpression { NodeType: ExpressionType.Not, Operand: MemberExpression field }
                && field.Type == typeof(bool))
                TryAdd(field, Expression.Constant(false));
        }

        bool TryAdd(Expression member, Expression comparison)
        {
            if (!SearchIndexExpressions.TryReadMemberPath(member, out var path) || !SearchIndexExpressions.TryReadConstant(comparison, out var raw)
                || SearchScalarValues.NormalizeValue(raw) is not { } value || !_indexes.TryGetValue(path, out var index)
                || !index.TryNormalizeValue(value, out var normalized)) return false;
            var slot = ExactSlot(path, normalized.GetType());
            if (slot < 0) return false;
            tests.Add((slot, normalized));
            return true;
        }
    }

    // Keep an immutable lookup description between locks. Only the hash-join path
    // needs a copy of the entire posting, and only when it actually loads that end.
    public IReadOnlyCollection<string> CopyRelationshipKeys(RelationshipFilter local, RelationshipOptions limits,
        CancellationToken token)
    {
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            var posted = _indexesByDefinition[local.Slot].BorrowExact(local.Value!);
            if (posted is null) return [];
            if (posted.Count > limits.MaximumCandidates)
                throw new RelationshipLimitException(nameof(limits.MaximumCandidates));
            var budget = new RelationshipBudget(limits);
            var keys = new List<string>(posted.Count);
            foreach (var key in posted)
            {
                token.ThrowIfCancellationRequested();
                budget.Add(key);
                keys.Add(key);
            }
            return keys;
        }
        finally { _lock.ExitReadLock(); }
    }

    // Physical keys remain private to this endpoint. Only typed scalar values cross the link.
    public RelationshipSlice SelectLinkedKeys(int slot, HashSet<string>? filter, HashSet<object>? allowed,
        RelationshipOptions limits, CancellationToken token)
    {
        if (filter?.Count == 0 || allowed?.Count == 0) return new();
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try { return SelectLinkedKeysUnderLock(slot, filter, allowed, limits, token); }
        finally { _lock.ExitReadLock(); }
    }

    // Borrow a single exact posting only while the ordinary index is locked. If the
    // relationship key is private, acquire the private lock second. No reverse path,
    // I/O, application callback or mutable posting escapes these two read locks.
    public RelationshipSlice SelectFromPosting(RelationshipFilter localFilter, IRelationshipSearchIndex<TContract> keys,
        int slot, HashSet<object>? allowed, RelationshipOptions limits, CancellationToken token)
    {
        if (localFilter.Count == 0 || allowed?.Count == 0) return new();
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            var filter = _indexesByDefinition[localFilter.Slot].BorrowExact(localFilter.Value!);
            if (filter is null) return new();
            return ReferenceEquals(this, keys)
                ? SelectLinkedKeysUnderLock(slot, filter, allowed, limits, token)
                : keys.SelectLinkedKeys(slot, filter, allowed, limits, token);
        }
        finally { _lock.ExitReadLock(); }
    }

    private RelationshipSlice SelectLinkedKeysUnderLock(int slot, HashSet<string>? filter, HashSet<object>? allowed,
        RelationshipOptions limits, CancellationToken token)
    {
        var result = new RelationshipSlice();
        var budget = new RelationshipBudget(limits);
        var localCount = filter?.Count ?? _rows.Count;
        var index = _indexesByDefinition[slot];
        if (allowed is not null && allowed.Count < localCount)
        {
            // Count actual fan-out. One very popular ID can make walking the local
            // filter cheaper than reading even one reverse posting.
            long cost = 0;
            foreach (var value in allowed)
            {
                token.ThrowIfCancellationRequested();
                cost += index.BorrowExact(value)?.Count ?? 0;
                if (cost >= localCount) break;
            }
            if (cost < localCount)
            {
                foreach (var value in allowed)
                {
                    token.ThrowIfCancellationRequested();
                    if (index.BorrowExact(value) is not { } posted) continue;
                    foreach (var key in posted)
                    {
                        token.ThrowIfCancellationRequested();
                        if (filter is null || filter.Contains(key)) Add(key, value);
                    }
                }
                return result;
            }
        }
        if (localCount > limits.MaximumCandidates)
            throw new RelationshipLimitException(nameof(limits.MaximumCandidates));
        IEnumerable<string> local = filter is null ? _rows.Keys : filter;
        foreach (var key in local)
        {
            token.ThrowIfCancellationRequested();
            if (_rows.TryGetValue(key, out var row) && row.Get(slot) is { } value
                && (allowed is null || allowed.Contains(value))) Add(key, value);
        }
        return result;

        void Add(string key, object value)
        {
            budget.Add(key, value);
            result.Keys.Add(key);
            result.Values.Add(value);
        }
    }
}

internal sealed record RelationshipFilter(HashSet<string>? Keys, bool Indexed,
    int Slot = -1, object? Value = null, int? PostingCount = null)
{
    internal int? Count => Keys?.Count ?? PostingCount;
}

internal sealed class RelationshipSlice
{
    internal List<string> Keys { get; } = [];
    internal HashSet<object> Values { get; } = [];
}
