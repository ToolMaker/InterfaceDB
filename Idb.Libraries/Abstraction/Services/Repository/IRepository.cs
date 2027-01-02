// Copyright (c) 2025-2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories;

/// <summary>
/// Provides persistence operations for contract instances backed by a concrete storage medium.
/// Serves as the entry point for callers, delegating query/command flows to the index manager while
/// managing repository-level concerns such as scope discovery and storage policy selection.
/// </summary>
/// <remarks>
/// Query and Search predicates may read only indexed row members. This includes every
/// branch and any residual checks. Use <c>QueryManyAsync(row => row.IndexedKey == key)
/// .Where(row => ClientTest(row))</c> to run a second predicate on returned rows.
/// A constant true predicate explicitly requests all visible rows.
/// </remarks>
/// <typeparam name="TContract">Contract interface serviced by the repository.</typeparam>
public interface IRepository<TContract>
    where TContract : class, IStoredContract<TContract>
{
    /// <summary>
    /// Identifies the repository implementation type (file system, memory, etc.).
    /// </summary>
    ContractRepositoryType RepositoryType { get; }
    /// <summary>The selected contract version, or null before a managed repository selects a version.</summary>
    string? RunningVersion => null;

    /// <summary>
    /// Performs one-time setup such as directory creation and migration execution.
    /// </summary>
    /// <param name="cancellationToken">Token that propagates cancellation.</param>
    ValueTask InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists the supplied entity if its envelope revision exactly matches committed storage.
    /// The repository updates indexes after the provider commits the staged envelope.
    /// </summary>
    /// <param name="entityToSave">Contract instance to store.</param>
    /// <param name="cancellationToken">Token that propagates cancellation.</param>
    /// <returns>
    /// The accepted entity and its revision. A supported unchanged save can keep
    /// the current revision when SkipUnchangedSaves is enabled. Stale revisions
    /// still conflict under the default policy. Use the returned entity for further edits.
    /// </returns>
    ValueTask<TContract> SaveAsync(
        TContract entityToSave,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists multiple entities using the repository's configured bulk-write policy.
    /// </summary>
    /// <returns>Canonical entities in input order, including unchanged items that kept their revision.</returns>
    ValueTask<IReadOnlyList<TContract>> SaveManyAsync(
        IEnumerable<TContract> entitiesToSave,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the exact persisted object identified by its envelope.
    /// </summary>
    /// <returns><c>true</c> when active storage existed; otherwise <c>false</c>.</returns>
    ValueTask<bool> DeleteAsync(
        TContract entityToDelete,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the first matching instance. The planner can narrow the candidates
    /// using declared indexes and rechecks the expression on the resulting objects.
    /// </summary>
    /// <param name="filterFunction">Expression used to locate the entity.</param>
    /// <param name="cancellationToken">Token that propagates cancellation.</param>
    /// <returns>The entity that matches the predicate, or a default value when not found (implementation-specific).</returns>
    ValueTask<TContract?> QueryAsync(
        Expression<Func<TContract, bool>> filterFunction,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Queries the repository for the first entity of the requested implementation/interface type that satisfies the predicate.
    /// </summary>
    ValueTask<TImplementation?> QueryAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterFunction,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract;

    /// <summary>
    /// Streams every entity matching the indexed filter. A subsequent LINQ
    /// <c>Where</c> on this stream runs on the consumer and may read any returned field.
    /// </summary>
    IAsyncEnumerable<TContract> QueryManyAsync(
        Expression<Func<TContract, bool>> filterFunction,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams every entity of the requested implementation/interface type matching the supplied predicate.
    /// </summary>
    IAsyncEnumerable<TImplementation> QueryManyAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterFunction,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract;

    /// <summary>
    /// Streams every entity matching the supplied expression, using search indexes when possible.
    /// </summary>
    IAsyncEnumerable<TContract> SearchManyAsync(
        Expression<Func<TContract, bool>> filterExpression,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams every entity of the requested implementation/interface type matching the supplied expression.
    /// </summary>
    IAsyncEnumerable<TImplementation> SearchManyAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterExpression,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract;

    /// <summary>
    /// Streams entities whose logical storage key equals the supplied value.
    /// This is an envelope-cache equality lookup, not a predicate scan.
    /// </summary>
    IAsyncEnumerable<TContract> QueryManyByStorageKeyAsync(
        string storageKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the first matching entity, or <c>null</c> when no entity matches.
    /// </summary>
    ValueTask<TContract?> QueryFirstAsync(
        Expression<Func<TContract, bool>> filterFunction,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the first matching entity of the requested implementation/interface type, or <c>null</c>.
    /// </summary>
    ValueTask<TImplementation?> QueryFirstAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterFunction,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract;

    /// <summary>
    /// Returns the first matching entity using search indexes when possible, or <c>null</c>.
    /// </summary>
    ValueTask<TContract?> SearchFirstAsync(
        Expression<Func<TContract, bool>> filterExpression,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the first matching entity of the requested implementation/interface type using search indexes when possible, or <c>null</c>.
    /// </summary>
    ValueTask<TImplementation?> SearchFirstAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterExpression,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract;

    /// <summary>
    /// Returns the first entity whose logical storage key equals the supplied value, or <c>null</c>.
    /// This is an envelope-cache equality lookup, not a predicate scan.
    /// </summary>
    ValueTask<TContract?> QueryFirstByStorageKeyAsync(
        string storageKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns exactly one matching entity.
    /// </summary>
    ValueTask<TContract> QuerySingleAsync(
        Expression<Func<TContract, bool>> filterFunction,
        CancellationToken cancellationToken = default,
        Func<Exception>? noneExceptionFactory = null,
        Func<Exception>? multipleExceptionFactory = null);

    /// <summary>
    /// Returns exactly one matching entity of the requested implementation/interface type.
    /// </summary>
    ValueTask<TImplementation> QuerySingleAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterFunction,
        CancellationToken cancellationToken = default,
        Func<Exception>? noneExceptionFactory = null,
        Func<Exception>? multipleExceptionFactory = null)
        where TImplementation : class, TContract;

    /// <summary>
    /// Returns one matching entity or <c>null</c>, and rejects multiple matches.
    /// </summary>
    ValueTask<TContract?> QuerySingleOrDefaultAsync(
        Expression<Func<TContract, bool>> filterFunction,
        CancellationToken cancellationToken = default,
        Func<Exception>? multipleExceptionFactory = null);

    /// <summary>
    /// Returns one matching entity of the requested implementation/interface type or <c>null</c>, and rejects multiple matches.
    /// </summary>
    ValueTask<TImplementation?> QuerySingleOrDefaultAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> filterFunction,
        CancellationToken cancellationToken = default,
        Func<Exception>? multipleExceptionFactory = null)
        where TImplementation : class, TContract;

    /// <summary>Page a concrete implementation using its mapped, indexed contract properties.
    /// A compatible embedded store also accepts an eligibility filter over a sealed type's own scalar indexes.</summary>
    ValueTask<IPage<TImplementation>> QueryPageAsync<TImplementation>(
        Expression<Func<TImplementation, bool>>? match = null, int pageSize = 100, string? continuation = null,
        Expression<Func<TImplementation, bool>>? filter = null, QueryOrder<TImplementation>? order = null,
        PageConsistency consistency = PageConsistency.Automatic, int maximumCandidates = 10_000,
        bool allowApproximate = false, int offset = 0, CancellationToken cancellationToken = default,
        Action<PaginationOptions<TImplementation>>? pagination = null, int? pageNumber = null)
        where TImplementation : class, TContract =>
        ImplementationQuery<TContract, TImplementation>.ReadAsync(this, filter, match, null, order, pageSize,
            continuation, consistency, maximumCandidates, allowApproximate, offset, cancellationToken, pagination, pageNumber);

    /// <summary>Apply the implementation restriction to every branch before nearest selection.</summary>
    async ValueTask<IMultiIndexPage<TImplementation>> QueryPageAsync<TImplementation>(
        Expression<Func<TImplementation, bool>>[] branches, int pageSize = 100, string? continuation = null,
        Expression<Func<TImplementation, bool>>? filter = null, QueryOrder<TImplementation>? order = null,
        PageConsistency consistency = PageConsistency.Automatic, int maximumCandidates = 10_000,
        bool allowApproximate = false, int offset = 0, CancellationToken cancellationToken = default,
        Action<PaginationOptions<TImplementation>>? pagination = null, int? pageNumber = null)
        where TImplementation : class, TContract
    {
        ArgumentNullException.ThrowIfNull(branches);
        return (IMultiIndexPage<TImplementation>)await ImplementationQuery<TContract, TImplementation>.ReadAsync(
            this, filter, null, branches, order, pageSize, continuation, consistency, maximumCandidates, allowApproximate,
            offset, cancellationToken, pagination, pageNumber).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks whether an entity with equivalent identity already exists.
    /// Delegates to the index manager so inexpensive index lookups can short-circuit the operation.
    /// </summary>
    /// <param name="entityToCheck">Contract instance to compare.</param>
    /// <param name="cancellationToken">Token that propagates cancellation.</param>
    /// <returns><c>true</c> if the repository already contains the entity.</returns>
    ValueTask<bool> ExistsAsync(
        TContract entityToCheck,
        CancellationToken cancellationToken = default);

}

