// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Peers;
public sealed partial class PeerReplicatedRepository<T> where T : class, IStoredContract<T>
{
    public ValueTask<bool> ExistsAsync(T entityToCheck, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(repository => repository.ExistsAsync(entityToCheck, cancellationToken), cancellationToken);
    // Reject invalid filters before opening a lease or synchronizing either endpoint.
    private ValueTask<TResult> WithRepositoryAsync<TRow, TResult>(Expression<Func<TRow, bool>> filter,
        Func<IRepository<T>, ValueTask<TResult>> operation, CancellationToken token)
        where TRow : T
    {
        SearchIndexMetadata.ValidateFilter<T, TRow>(filter);
        return WithRepositoryAsync(operation, token);
    }

    private IAsyncEnumerable<TRow> StreamAsync<TRow>(Expression<Func<TRow, bool>> filter,
        Func<IRepository<T>, IAsyncEnumerable<TRow>> operation, CancellationToken token)
        where TRow : T
    {
        SearchIndexMetadata.ValidateFilter<T, TRow>(filter);
        return StreamAsync(operation, token);
    }

    public ValueTask<T?> QueryAsync(Expression<Func<T, bool>> filterFunction, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(filterFunction, repository => repository.QueryAsync(filterFunction, cancellationToken), cancellationToken);
    public ValueTask<TImplementation?> QueryAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterFunction, CancellationToken cancellationToken = default) where TImplementation : class, T
        => WithRepositoryAsync(filterFunction, repository => repository.QueryAsync(filterFunction, cancellationToken), cancellationToken);
    public IAsyncEnumerable<T> QueryManyAsync(Expression<Func<T, bool>> filterFunction, CancellationToken cancellationToken = default)
        => StreamAsync(filterFunction, repository => repository.QueryManyAsync(filterFunction, cancellationToken), cancellationToken);
    public IAsyncEnumerable<TImplementation> QueryManyAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterFunction, CancellationToken cancellationToken = default) where TImplementation : class, T
        => StreamAsync(filterFunction, repository => repository.QueryManyAsync(filterFunction, cancellationToken), cancellationToken);
    public IAsyncEnumerable<T> SearchManyAsync(Expression<Func<T, bool>> filterExpression, CancellationToken cancellationToken = default)
        => StreamAsync(filterExpression, repository => repository.SearchManyAsync(filterExpression, cancellationToken), cancellationToken);
    public IAsyncEnumerable<TImplementation> SearchManyAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterExpression, CancellationToken cancellationToken = default) where TImplementation : class, T
        => StreamAsync(filterExpression, repository => repository.SearchManyAsync(filterExpression, cancellationToken), cancellationToken);
    public IAsyncEnumerable<T> QueryManyByStorageKeyAsync(string storageKey, CancellationToken cancellationToken = default)
        => StreamAsync(repository => repository.QueryManyByStorageKeyAsync(storageKey, cancellationToken), cancellationToken);
    public ValueTask<T?> QueryFirstAsync(Expression<Func<T, bool>> filterFunction, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(filterFunction, repository => repository.QueryFirstAsync(filterFunction, cancellationToken), cancellationToken);
    public ValueTask<TImplementation?> QueryFirstAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterFunction, CancellationToken cancellationToken = default) where TImplementation : class, T
        => WithRepositoryAsync(filterFunction, repository => repository.QueryFirstAsync(filterFunction, cancellationToken), cancellationToken);
    public ValueTask<T?> SearchFirstAsync(Expression<Func<T, bool>> filterExpression, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(filterExpression, repository => repository.SearchFirstAsync(filterExpression, cancellationToken), cancellationToken);
    public ValueTask<TImplementation?> SearchFirstAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterExpression, CancellationToken cancellationToken = default) where TImplementation : class, T
        => WithRepositoryAsync(filterExpression, repository => repository.SearchFirstAsync(filterExpression, cancellationToken), cancellationToken);
    public ValueTask<T?> QueryFirstByStorageKeyAsync(string storageKey, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(repository => repository.QueryFirstByStorageKeyAsync(storageKey, cancellationToken), cancellationToken);
    public ValueTask<T> QuerySingleAsync(Expression<Func<T, bool>> filterFunction, CancellationToken cancellationToken = default,
        Func<Exception>? noneExceptionFactory = null, Func<Exception>? multipleExceptionFactory = null)
        => WithRepositoryAsync(filterFunction, repository => repository.QuerySingleAsync(filterFunction, cancellationToken, noneExceptionFactory, multipleExceptionFactory), cancellationToken);
    public ValueTask<TImplementation> QuerySingleAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterFunction, CancellationToken cancellationToken = default,
        Func<Exception>? noneExceptionFactory = null, Func<Exception>? multipleExceptionFactory = null) where TImplementation : class, T
        => WithRepositoryAsync(filterFunction, repository => repository.QuerySingleAsync(filterFunction, cancellationToken, noneExceptionFactory, multipleExceptionFactory), cancellationToken);
    public ValueTask<T?> QuerySingleOrDefaultAsync(Expression<Func<T, bool>> filterFunction, CancellationToken cancellationToken = default,
        Func<Exception>? multipleExceptionFactory = null)
        => WithRepositoryAsync(filterFunction, repository => repository.QuerySingleOrDefaultAsync(filterFunction, cancellationToken, multipleExceptionFactory), cancellationToken);
    public ValueTask<TImplementation?> QuerySingleOrDefaultAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterFunction, CancellationToken cancellationToken = default,
        Func<Exception>? multipleExceptionFactory = null) where TImplementation : class, T
        => WithRepositoryAsync(filterFunction, repository => repository.QuerySingleOrDefaultAsync(filterFunction, cancellationToken, multipleExceptionFactory), cancellationToken);
}
