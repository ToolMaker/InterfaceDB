using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Envelopes;

namespace InterfaceDB.Networking.Tcp.Repositories;

public sealed partial class TcpRepository<TContract> where TContract : class, IStoredContract<TContract>
{
    // Resolve the optional physical hint only after admission, account and scope
    // binding. Never use a client-provided key to expand a data partition.
    private ReadPlan? ExistingRead(TContract? item, bool updating = false)
        => !_options.BatchMutationReads || !_options.UseChangeTrackingForKeyedOperations
            || item is null || _options.RecordProjection is not null ? null
            : new((lease, _) => ValueTask.FromResult(new PreparedSource(lease,
                ExistingKey: lease.SupportsKeyedReads ? item.Envelope?.EnvelopeCacheKey : null)),
                UpdateKey: updating && _options.UseConcurrentUpdates ? () =>
                    item.Envelope is { RevisionTimestampUtcMicroseconds: > 0 } envelope
                        && EnvelopeWriteCoordinator<TContract>.ImportedRevision(envelope) == 0
                        ? envelope.EnvelopeCacheKey : null : null);

    public ValueTask<TContract> SaveAsync(TContract entityToSave, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(repository => repository.SaveAsync(entityToSave, cancellationToken), cancellationToken,
            ExistingRead(entityToSave, updating: true), Access.Keyed);
    public ValueTask<IReadOnlyList<TContract>> SaveManyAsync(IEnumerable<TContract> entitiesToSave, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entitiesToSave);
        var inputs = entitiesToSave.Take(_options.Connection.Limits.MaximumBatchItems).ToArray();
        if (inputs.Length >= _options.Connection.Limits.MaximumBatchItems)
            throw new ArgumentException("The batch exceeds the configured limit including repository metadata.");
        // Resolve hints after authorization, just like a named update. Imports,
        // replacements and projected writes must follow their own validation paths.
        ReadPlan? prepare = _options.UseBatchWritePipeline && _options.UseBatchCommitCursors
            && _options.BatchMutationReads && inputs.Length > 1 && CanReusePlainKeyMetadata
            ? new((lease, _) =>
            {
                if (lease is IBatchInsertLease batch && inputs.Length < lease.Limits.MaximumBatchItems
                    && Array.TrueForAll(inputs, static item => item is { Envelope: null }))
                    batch.PrepareInsert(inputs.Length);
                return ValueTask.FromResult(new PreparedSource(lease));
            }) : null;
        return WithRepositoryAsync(repository => repository.SaveManyAsync(inputs, cancellationToken),
            cancellationToken, prepare, Access.Keyed);
    }
    public ValueTask<bool> DeleteAsync(TContract entityToDelete, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(repository => repository.DeleteAsync(entityToDelete, cancellationToken), cancellationToken,
            ExistingRead(entityToDelete), Access.Keyed);
    public ValueTask<bool> ExistsAsync(TContract entityToCheck, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(repository => repository.ExistsAsync(entityToCheck, cancellationToken), cancellationToken,
            ExistingRead(entityToCheck), Access.KeyedRead);
    // Keep ordinary all-row streams on the sequential snapshot path. Field
    // predicates share server translation, bounds and rechecks with Search.
    private static Access QueryAccess<T>(Expression<Func<T, bool>> predicate)
        => predicate?.Body is ConstantExpression ? Access.UnindexedSnapshot : Access.Search;

    public ValueTask<TContract?> QueryAsync(Expression<Func<TContract, bool>> filterFunction, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(repository => repository.QueryAsync(filterFunction, cancellationToken), cancellationToken, PrepareSearch(filterFunction, first: true), QueryAccess(filterFunction));
    public ValueTask<TImplementation?> QueryAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterFunction, CancellationToken cancellationToken = default) where TImplementation : class, TContract
        => WithRepositoryAsync(repository => repository.QueryAsync(filterFunction, cancellationToken), cancellationToken, PrepareSearch(filterFunction, first: true), QueryAccess(filterFunction));
    public IAsyncEnumerable<TContract> QueryManyAsync(Expression<Func<TContract, bool>> filterFunction, CancellationToken cancellationToken = default)
        => StreamAsync(repository => repository.QueryManyAsync(filterFunction, cancellationToken), cancellationToken, QueryAccess(filterFunction), PrepareSearch(filterFunction));
    public IAsyncEnumerable<TImplementation> QueryManyAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterFunction, CancellationToken cancellationToken = default) where TImplementation : class, TContract
        => StreamAsync(repository => repository.QueryManyAsync(filterFunction, cancellationToken), cancellationToken, QueryAccess(filterFunction), PrepareSearch(filterFunction));
    public IAsyncEnumerable<TContract> SearchManyAsync(Expression<Func<TContract, bool>> filterExpression, CancellationToken cancellationToken = default)
        => StreamAsync(repository => repository.SearchManyAsync(filterExpression, cancellationToken), cancellationToken,
            Access.Search, PrepareSearch(filterExpression));
    public IAsyncEnumerable<TImplementation> SearchManyAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterExpression, CancellationToken cancellationToken = default) where TImplementation : class, TContract
        => StreamAsync(repository => repository.SearchManyAsync(filterExpression, cancellationToken), cancellationToken,
            Access.Search, PrepareSearch(filterExpression));
    public IAsyncEnumerable<TContract> QueryManyByStorageKeyAsync(string storageKey, CancellationToken cancellationToken = default)
        => StreamAsync(repository => repository.QueryManyByStorageKeyAsync(storageKey, cancellationToken), cancellationToken, Access.KeyedRead);
    public ValueTask<TContract?> QueryFirstAsync(Expression<Func<TContract, bool>> filterFunction, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(repository => repository.QueryFirstAsync(filterFunction, cancellationToken), cancellationToken, PrepareSearch(filterFunction, first: true), QueryAccess(filterFunction));
    public ValueTask<TImplementation?> QueryFirstAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterFunction, CancellationToken cancellationToken = default) where TImplementation : class, TContract
        => WithRepositoryAsync(repository => repository.QueryFirstAsync(filterFunction, cancellationToken), cancellationToken, PrepareSearch(filterFunction, first: true), QueryAccess(filterFunction));
    public ValueTask<TContract?> SearchFirstAsync(Expression<Func<TContract, bool>> filterExpression, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(repository => repository.SearchFirstAsync(filterExpression, cancellationToken), cancellationToken,
            PrepareSearch(filterExpression, first: true), Access.Search);
    public ValueTask<TImplementation?> SearchFirstAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterExpression, CancellationToken cancellationToken = default) where TImplementation : class, TContract
        => WithRepositoryAsync(repository => repository.SearchFirstAsync(filterExpression, cancellationToken), cancellationToken,
            PrepareSearch(filterExpression, first: true), Access.Search);
    public ValueTask<TContract?> QueryFirstByStorageKeyAsync(string storageKey, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(repository => repository.QueryFirstByStorageKeyAsync(storageKey, cancellationToken), cancellationToken, access: Access.KeyedRead);
    public ValueTask<TContract> QuerySingleAsync(Expression<Func<TContract, bool>> filterFunction, CancellationToken cancellationToken = default,
        Func<Exception>? noneExceptionFactory = null, Func<Exception>? multipleExceptionFactory = null)
        => WithRepositoryAsync(repository => repository.QuerySingleAsync(filterFunction, cancellationToken, noneExceptionFactory, multipleExceptionFactory),
            cancellationToken, PrepareSearch(filterFunction), QueryAccess(filterFunction));
    public ValueTask<TImplementation> QuerySingleAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterFunction, CancellationToken cancellationToken = default,
        Func<Exception>? noneExceptionFactory = null, Func<Exception>? multipleExceptionFactory = null) where TImplementation : class, TContract
        => WithRepositoryAsync(repository => repository.QuerySingleAsync(filterFunction, cancellationToken, noneExceptionFactory, multipleExceptionFactory),
            cancellationToken, PrepareSearch(filterFunction), QueryAccess(filterFunction));
    public ValueTask<TContract?> QuerySingleOrDefaultAsync(Expression<Func<TContract, bool>> filterFunction, CancellationToken cancellationToken = default,
        Func<Exception>? multipleExceptionFactory = null)
        => WithRepositoryAsync(repository => repository.QuerySingleOrDefaultAsync(filterFunction, cancellationToken, multipleExceptionFactory),
            cancellationToken, PrepareSearch(filterFunction), QueryAccess(filterFunction));
    public ValueTask<TImplementation?> QuerySingleOrDefaultAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterFunction, CancellationToken cancellationToken = default,
        Func<Exception>? multipleExceptionFactory = null) where TImplementation : class, TContract
        => WithRepositoryAsync(repository => repository.QuerySingleOrDefaultAsync(filterFunction, cancellationToken, multipleExceptionFactory),
            cancellationToken, PrepareSearch(filterFunction), QueryAccess(filterFunction));
}
