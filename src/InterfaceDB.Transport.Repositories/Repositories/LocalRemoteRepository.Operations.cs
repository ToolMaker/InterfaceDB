// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;

namespace InterfaceDB.Networking.Tcp.Managed;

public sealed partial class LocalRemoteRepository<TContract> where TContract : class, IStoredContract<TContract>
{
    private static void ValidateEntityVersion(TContract entity, string? activeVersion)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (entity.Envelope is { } envelope && envelope.VersionTag != activeVersion)
            throw new RepositoryVersionChangedException(envelope.VersionTag, activeVersion);
    }

    public ValueTask<TContract> SaveAsync(TContract entityToSave, CancellationToken cancellationToken = default)
        => WithWritableRepositoryAsync(repository => { ValidateEntityVersion(entityToSave, repository.RunningVersion); return repository.SaveAsync(entityToSave, cancellationToken); }, cancellationToken);
    public ValueTask<IReadOnlyList<TContract>> SaveManyAsync(IEnumerable<TContract> entitiesToSave, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entitiesToSave);
        var inputs = entitiesToSave.Take(100_001).ToArray();
        if (inputs.Length > 100_000) throw new ArgumentException("Batch exceeds the repository limit.", nameof(entitiesToSave));
        return WithWritableRepositoryAsync(repository => { foreach (var entity in inputs) ValidateEntityVersion(entity, repository.RunningVersion); return repository.SaveManyAsync(inputs, cancellationToken); }, cancellationToken);
    }
    public ValueTask<bool> DeleteAsync(TContract entityToDelete, CancellationToken cancellationToken = default)
        => WithWritableRepositoryAsync(repository => { ValidateEntityVersion(entityToDelete, repository.RunningVersion); return repository.DeleteAsync(entityToDelete, cancellationToken); }, cancellationToken);
    public ValueTask<bool> ExistsAsync(TContract entityToCheck, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(repository => repository.ExistsAsync(entityToCheck, cancellationToken), cancellationToken);
    // Reject invalid filters before opening a lease or synchronizing either endpoint.
    private ValueTask<TResult> WithRepositoryAsync<TRow, TResult>(Expression<Func<TRow, bool>> filter,
        Func<IRepository<TContract>, ValueTask<TResult>> operation, CancellationToken token)
        where TRow : TContract
    {
        if (!MarkerQueries<TContract>.IsSearch(filter)) SearchIndexMetadata.ValidateFilter<TContract, TRow>(filter);
        return WithRepositoryAsync(operation, token);
    }

    private IAsyncEnumerable<TRow> StreamAsync<TRow>(Expression<Func<TRow, bool>> filter,
        Func<IRepository<TContract>, IAsyncEnumerable<TRow>> operation, CancellationToken token)
        where TRow : class, TContract
    {
        if (MarkerQueries<TContract>.IsSearch(filter)) return StreamAsync(operation, token);
        SearchIndexMetadata.ValidateFilter<TContract, TRow>(filter);
        return StreamAsync(operation, token, (source, ct) => source.TryReadSnapshotAsync(filter, ct));
    }

    public ValueTask<TContract?> QueryAsync(Expression<Func<TContract, bool>> filterFunction, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(filterFunction, repository => repository.QueryAsync(filterFunction, cancellationToken), cancellationToken);
    public ValueTask<TImplementation?> QueryAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterFunction, CancellationToken cancellationToken = default) where TImplementation : class, TContract
        => WithRepositoryAsync(filterFunction, repository => repository.QueryAsync(filterFunction, cancellationToken), cancellationToken);
    public IAsyncEnumerable<TContract> QueryManyAsync(Expression<Func<TContract, bool>> filterFunction, CancellationToken cancellationToken = default)
        => StreamAsync(filterFunction, repository => repository.QueryManyAsync(filterFunction, cancellationToken), cancellationToken);
    public IAsyncEnumerable<TImplementation> QueryManyAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterFunction, CancellationToken cancellationToken = default) where TImplementation : class, TContract
        => StreamAsync(filterFunction, repository => repository.QueryManyAsync(filterFunction, cancellationToken), cancellationToken);
    public IAsyncEnumerable<TContract> SearchManyAsync(Expression<Func<TContract, bool>> filterExpression, CancellationToken cancellationToken = default)
        => StreamAsync(filterExpression, repository => repository.SearchManyAsync(filterExpression, cancellationToken), cancellationToken);
    public IAsyncEnumerable<TImplementation> SearchManyAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterExpression, CancellationToken cancellationToken = default) where TImplementation : class, TContract
        => StreamAsync(filterExpression, repository => repository.SearchManyAsync(filterExpression, cancellationToken), cancellationToken);
    public IAsyncEnumerable<TContract> QueryManyByStorageKeyAsync(string storageKey, CancellationToken cancellationToken = default)
        => StreamAsync(repository => repository.QueryManyByStorageKeyAsync(storageKey, cancellationToken), cancellationToken);
    public ValueTask<TContract?> QueryFirstAsync(Expression<Func<TContract, bool>> filterFunction, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(filterFunction, repository => repository.QueryFirstAsync(filterFunction, cancellationToken), cancellationToken);
    public ValueTask<TImplementation?> QueryFirstAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterFunction, CancellationToken cancellationToken = default) where TImplementation : class, TContract
        => WithRepositoryAsync(filterFunction, repository => repository.QueryFirstAsync(filterFunction, cancellationToken), cancellationToken);
    public ValueTask<TContract?> SearchFirstAsync(Expression<Func<TContract, bool>> filterExpression, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(filterExpression, repository => repository.SearchFirstAsync(filterExpression, cancellationToken), cancellationToken);
    public ValueTask<TImplementation?> SearchFirstAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterExpression, CancellationToken cancellationToken = default) where TImplementation : class, TContract
        => WithRepositoryAsync(filterExpression, repository => repository.SearchFirstAsync(filterExpression, cancellationToken), cancellationToken);
    public ValueTask<TContract?> QueryFirstByStorageKeyAsync(string storageKey, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(repository => repository.QueryFirstByStorageKeyAsync(storageKey, cancellationToken), cancellationToken);
    public ValueTask<TContract> QuerySingleAsync(Expression<Func<TContract, bool>> filterFunction, CancellationToken cancellationToken = default,
        Func<Exception>? noneExceptionFactory = null, Func<Exception>? multipleExceptionFactory = null)
        => WithRepositoryAsync(filterFunction, repository => repository.QuerySingleAsync(filterFunction, cancellationToken, noneExceptionFactory, multipleExceptionFactory), cancellationToken);
    public ValueTask<TImplementation> QuerySingleAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterFunction, CancellationToken cancellationToken = default,
        Func<Exception>? noneExceptionFactory = null, Func<Exception>? multipleExceptionFactory = null) where TImplementation : class, TContract
        => WithRepositoryAsync(filterFunction, repository => repository.QuerySingleAsync(filterFunction, cancellationToken, noneExceptionFactory, multipleExceptionFactory), cancellationToken);
    public ValueTask<TContract?> QuerySingleOrDefaultAsync(Expression<Func<TContract, bool>> filterFunction, CancellationToken cancellationToken = default,
        Func<Exception>? multipleExceptionFactory = null)
        => WithRepositoryAsync(filterFunction, repository => repository.QuerySingleOrDefaultAsync(filterFunction, cancellationToken, multipleExceptionFactory), cancellationToken);
    public ValueTask<TImplementation?> QuerySingleOrDefaultAsync<TImplementation>(Expression<Func<TImplementation, bool>> filterFunction, CancellationToken cancellationToken = default,
        Func<Exception>? multipleExceptionFactory = null) where TImplementation : class, TContract
        => WithRepositoryAsync(filterFunction, repository => repository.QuerySingleOrDefaultAsync(filterFunction, cancellationToken, multipleExceptionFactory), cancellationToken);
}

/// <summary>An edit was loaded before a baseline change. Reload it before issuing a new command.</summary>
public sealed class RepositoryVersionChangedException(string? previousVersion, string? activeVersion)
    : InvalidOperationException($"This edit belongs to version '{previousVersion}', but the repository runs '{activeVersion}'. Reload before saving.")
{
    public string? PreviousVersion { get; } = previousVersion;
    public string? ActiveVersion { get; } = activeVersion;
}
