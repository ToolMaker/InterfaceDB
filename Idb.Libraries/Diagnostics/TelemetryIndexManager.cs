// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Queries;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Reporting;

namespace InterfaceDB.Engine.Diagnostics;

/// <summary>Borrowed repository-operation boundary; preserves the provider's interfaces and ownership.</summary>
internal sealed class TelemetryIndexManager<T>(IIndexManager<T> inner, IDatabaseTelemetry telemetry) : IIndexManager<T>,
    ISearchContext<T>, IReportSource<T>, IReadResultOwnership, ILocalMutationSource, IIndexedCandidateSource<T>
    where T : class, IStoredContract<T>
{
    SearchIndexServices ISearchContext<T>.SearchServices
        => (inner as ISearchContext<T>)?.SearchServices ?? SearchIndexServices.Default;

    bool IReadResultOwnership.TransfersReadOwnership => inner is IReadResultOwnership { TransfersReadOwnership: true };
    long? ILocalMutationSource.MutationGeneration => (inner as ILocalMutationSource)?.MutationGeneration;

    IAsyncEnumerable<T>? IIndexedCandidateSource<T>.TryQueryCandidates(
        Expression<Func<T, bool>> predicate, IReadOnlyCollection<string> orderedPhysicalKeys, CancellationToken token)
    {
        try
        {
            var candidates = (inner as IIndexedCandidateSource<T>)?.TryQueryCandidates(predicate, orderedPhysicalKeys, token);
            return candidates is null ? null : DatabaseTelemetryOperation.ObserveStream(
                telemetry, DatabaseComponent.Repository, DatabaseOperation.Search, candidates, token);
        }
        catch (Exception exception)
        {
            DatabaseTelemetryScope.Start(telemetry, DatabaseComponent.Repository, DatabaseOperation.Search, log: true).Fail(exception);
            throw;
        }
    }

    private ValueTask<R> Observe<R>(DatabaseOperation operation, Func<ValueTask<R>> action)
        => DatabaseTelemetryOperation.ObserveAsync(telemetry, DatabaseComponent.Repository, operation, action, log: true);
    private IAsyncEnumerable<R> Observe<R>(DatabaseOperation operation, Func<IAsyncEnumerable<R>> source, CancellationToken token)
    {
        try { return DatabaseTelemetryOperation.ObserveStream(telemetry, DatabaseComponent.Repository, operation, source(), token); }
        catch (Exception exception)
        {
            DatabaseTelemetryScope.Start(telemetry, DatabaseComponent.Repository, operation, log: true).Fail(exception);
            throw;
        }
    }
    public ValueTask<T> SaveAsync(T entity, CancellationToken cancellationToken = default)
        => Observe(DatabaseOperation.Save, () => inner.SaveAsync(entity, cancellationToken));
    public ValueTask<IReadOnlyList<T>> SaveManyAsync(IEnumerable<T> entities, CancellationToken cancellationToken = default)
        => Observe(DatabaseOperation.SaveBatch, () => inner.SaveManyAsync(entities, cancellationToken));
    public ValueTask<bool> DeleteAsync(T entity, CancellationToken cancellationToken = default)
        => Observe(DatabaseOperation.Delete, () => inner.DeleteAsync(entity, cancellationToken));
    public ValueTask<bool> ExistsAsync(T entity, CancellationToken cancellationToken = default)
        => Observe(DatabaseOperation.Read, () => inner.ExistsAsync(entity, cancellationToken));
    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        => DatabaseTelemetryOperation.ObserveAsync(telemetry, DatabaseComponent.Repository, DatabaseOperation.Initialize,
            () => inner.InitializeAsync(cancellationToken), log: true);
    public IAsyncEnumerable<T> QueryAsync(Expression<Func<T, bool>> predicate, CancellationToken cancellationToken = default)
        => Observe(DatabaseOperation.Query, () => inner.QueryAsync(predicate, cancellationToken), cancellationToken);
    public bool SupportsReportScan => inner is IReportSource<T> { SupportsReportScan: true };
    public IAsyncEnumerable<T> ScanForReportAsync(CancellationToken cancellationToken = default)
        => Observe(DatabaseOperation.Query, () => ReportSource.Scan<T>(inner, cancellationToken), cancellationToken);
    public IAsyncEnumerable<R> QueryAsync<R>(Expression<Func<R, bool>> predicate, CancellationToken cancellationToken = default) where R : class, T
        => Observe(DatabaseOperation.Query, () => inner.QueryAsync(predicate, cancellationToken), cancellationToken);
    public IAsyncEnumerable<T> SearchAsync(Expression<Func<T, bool>> predicate, CancellationToken cancellationToken = default)
        => Observe(DatabaseOperation.Search, () => inner.SearchAsync(predicate, cancellationToken), cancellationToken);
    public IAsyncEnumerable<R> SearchAsync<R>(Expression<Func<R, bool>> predicate, CancellationToken cancellationToken = default) where R : class, T
        => Observe(DatabaseOperation.Search, () => inner.SearchAsync(predicate, cancellationToken), cancellationToken);
    public IAsyncEnumerable<T> QueryByStorageKeyAsync(string storageKey, CancellationToken cancellationToken = default)
        => Observe(DatabaseOperation.Read, () => inner.QueryByStorageKeyAsync(storageKey, cancellationToken), cancellationToken);
    public SearchQueryPlanExplanation ExplainSearch(Expression<Func<T, bool>> predicate) => inner.ExplainSearch(predicate);
}
