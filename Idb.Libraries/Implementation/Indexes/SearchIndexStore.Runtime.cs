// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;

namespace InterfaceDB.Engine.Indexes;

// Concrete types are discovered at runtime. Close the generic store once and
// dispatch through this interface without compiling delegates for each reopen.
internal interface IRuntimeSearchIndexStore : IDisposable
{
    bool HasIndexes { get; }
    ReadOnlyMemory<byte> SchemaFingerprint { get; }
    IReadOnlyList<Type> ValueTypes { get; }
    IDisposable BeginBulkLoad();
    void Upsert(string physicalKey, object entity);
    void Remove(string physicalKey);
    void UpsertValues(string physicalKey, IReadOnlyList<object?> values);
    void UpsertPrepared(string physicalKey, object?[] values);
    object?[]? GetValues(string physicalKey);
    bool MatchesCurrentValues(string physicalKey, object entity, string[] paths);
    HashSet<string>? TryEvaluate(LambdaExpression expression);
    HashSet<string> SelectEligible(LambdaExpression predicate, int maximum, PageExecution page, CancellationToken token);
}

internal sealed partial class SearchIndexStore<TContract> : ITypedSearchIndex<TContract> where TContract : class
{
    ReadOnlyMemory<byte> IRuntimeSearchIndexStore.SchemaFingerprint => SchemaFingerprint;
    IReadOnlyList<Type> IRuntimeSearchIndexStore.ValueTypes => ValueTypes;
    IDisposable IRuntimeSearchIndexStore.BeginBulkLoad() => BeginBulkLoad();
    void IRuntimeSearchIndexStore.Upsert(string physicalKey, object entity) => Upsert(physicalKey, (TContract)entity);
    void IRuntimeSearchIndexStore.UpsertValues(string physicalKey, IReadOnlyList<object?> values) => UpsertValues(physicalKey, values);
    void IRuntimeSearchIndexStore.UpsertPrepared(string physicalKey, object?[] values) => UpsertPrepared(physicalKey, values);

    // A residual filter can legitimately reject a candidate. Only compare
    // scalar fields used by this predicate, never unrelated documents.
    bool IRuntimeSearchIndexStore.MatchesCurrentValues(string physicalKey, object entity, string[] paths)
    {
        SearchScalarRow saved;
        _lock.EnterReadLock();
        try { if (!_rows.TryGetValue(physicalKey, out saved)) return false; }
        finally { _lock.ExitReadLock(); }

        // Rows are immutable. Run getters outside the lock.
        for (int i = 0; i < _definitions.Count; i++)
        {
            var field = _definitions[i];
            if ((field.Mode & SearchIndexMode.All) == 0 || Array.IndexOf(paths, field.Path) < 0) continue;
            if (!Equals(saved.Get(i), SearchScalarValues.NormalizeValue(field.Getter(entity)))) return false;
        }
        return true;
    }

    object?[]? IRuntimeSearchIndexStore.GetValues(string physicalKey) => GetValues(physicalKey);
    HashSet<string>? IRuntimeSearchIndexStore.TryEvaluate(LambdaExpression expression)
        => TryEvaluate((Expression<Func<TContract, bool>>)expression);

    HashSet<string> IRuntimeSearchIndexStore.SelectEligible(LambdaExpression predicate, int maximum,
        PageExecution page, CancellationToken token)
    {
        var expression = (Expression<Func<TContract, bool>>)predicate;
        var test = new RowFilter(_definitions, expression).Compile();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        ThrowIfDisposed();
        _lock.EnterReadLock();
        try
        {
            var narrowed = IsSimpleFilter(expression.Body, expression.Parameters[0]) ? EvaluateBoundedCore(expression, maximum) : null;
            foreach (var key in (IEnumerable<string>?)narrowed ?? _rows.Keys)
            {
                token.ThrowIfCancellationRequested();
                page.Keys++;
                if (!_rows.TryGetValue(key, out var row)) throw new InvalidDataException("Missing implementation index entry.");
                page.Rows++;
                if (test(row) && keys.Add(key)) page.CheckBudget(keys.Count, maximum);
            }
        }
        finally { _lock.ExitReadLock(); }
        return keys;
    }
}
