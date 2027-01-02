// Copyright (c) 2025-2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Queries;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Repositories.Reporting;

namespace InterfaceDB.Engine.Indexes;

/// <summary>
/// No-index implementation that forwards persistence to the envelope repository and scans for queries.
/// </summary>
/// <typeparam name="TContract">Contract interface represented by the manager.</typeparam>
public sealed class PassthroughIndexManager<TContract> : ISearchContext<TContract>, IIndexManager<TContract>, IReadResultOwnership, IFirstKeyReaderProvider<TContract>, IReportSource<TContract>, IRelationshipIndexProvider<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private readonly IEnvelopeRepository<TContract> _envelopeRepository;
    private readonly SearchIndexServices _services = SearchIndexServices.Default;
    SearchIndexServices ISearchContext<TContract>.SearchServices => _services;
    bool IReadResultOwnership.TransfersReadOwnership => _envelopeRepository is ICachedEnvelopeSource<TContract> { IsolatesCachedReads: true };
    public bool SupportsReportScan => _envelopeRepository is IReportSource<TContract> { SupportsReportScan: true };
    public IAsyncEnumerable<TContract> ScanForReportAsync(CancellationToken cancellationToken = default) =>
        QueryAccess<TContract>.GuardRead(_services, ReportSource.Scan<TContract>(_envelopeRepository, cancellationToken));
    private readonly RelationshipPublication<TContract>? _publication;
    RelationshipPublication<TContract>? IRelationshipIndexProvider<TContract>.Publication => _publication;
    IEnvelopeRepository<TContract> IRelationshipIndexProvider<TContract>.Owner => _envelopeRepository;
    ITypedSearchIndex<TContract>? IRelationshipIndexProvider<TContract>.AvailableIndexes
        => null;

    public PassthroughIndexManager(IEnvelopeRepository<TContract> envelopeRepository)
    {
        _envelopeRepository = envelopeRepository ?? throw new ArgumentNullException(nameof(envelopeRepository));
    }

    internal PassthroughIndexManager(
        IEnvelopeRepository<TContract> envelopeRepository,
        RelationshipPublication<TContract>? publication, SearchIndexServices? services = null) : this(envelopeRepository)
    {
        _services = services ?? SearchIndexServices.Default;
        if (publication is not null && publication.Owns(envelopeRepository)) _publication = publication;
    }

    public async ValueTask<bool> ExistsAsync(TContract objToCheck, CancellationToken cancellationToken = default)
    {
        if (objToCheck is null)
        {
            throw new ArgumentNullException(nameof(objToCheck));
        }

        var envelope = objToCheck.Envelope;
        if (envelope is null) return false;
        return _envelopeRepository is IPhysicalEnvelopeLookup lookup
            ? await lookup.ExistsPhysicalAsync(envelope.EnvelopeCacheKey, cancellationToken).ConfigureAwait(false)
            : await _envelopeRepository.GetPhysicalAsync(envelope.EnvelopeCacheKey, cancellationToken).ConfigureAwait(false) is not null;
    }

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        => _envelopeRepository.InitializeAsync(cancellationToken);

    public ValueTask<bool> DeleteAsync(
        TContract entity,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return _envelopeRepository.DeleteAsync(entity, cancellationToken);
    }

    public IAsyncEnumerable<TContract> QueryAsync(
        Expression<Func<TContract, bool>> predicate,
        CancellationToken cancellationToken = default)
        => SearchAsync(predicate, cancellationToken);

    public IAsyncEnumerable<TImplementation> QueryAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> predicate,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract
        => SearchAsync(predicate, cancellationToken);

    public IAsyncEnumerable<TContract> SearchAsync(
        Expression<Func<TContract, bool>> predicate,
        CancellationToken cancellationToken = default)
    {
        SearchIndexMetadata.ValidateFilter<TContract, TContract>(predicate);
        return QueryInternalAsync(predicate, cancellationToken);
    }

    public IAsyncEnumerable<TImplementation> SearchAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> predicate,
        CancellationToken cancellationToken = default)
        where TImplementation : class, TContract
    {
        SearchIndexMetadata.ValidateFilter<TContract, TImplementation>(predicate);
        return QueryInternalAsync<TImplementation>(predicate, cancellationToken);
    }

    public SearchQueryPlanExplanation ExplainSearch(Expression<Func<TContract, bool>> predicate)
    {
        SearchIndexMetadata.ValidateFilter<TContract, TContract>(predicate);
        QueryAccess<TContract>.Filter(_services, predicate);
        return new SearchQueryPlanExplanation(
            "FullScan: no search indexes are configured.",
            UsesIndexes: false,
            EstimatedCandidateCount: null,
            EstimatedCost: double.PositiveInfinity,
            ResidualPredicateCount: 1);
    }

    IFirstKeyReader<TContract>? IFirstKeyReaderProvider<TContract>.FirstKeyReader =>
        _envelopeRepository as IFirstKeyReader<TContract>;

    public IAsyncEnumerable<TContract> QueryByStorageKeyAsync(
        string storageKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(storageKey))
        {
            throw new ArgumentException("Storage key cannot be null or whitespace.", nameof(storageKey));
        }

        return QueryByStorageKeyInternalAsync(storageKey, cancellationToken);
    }

    public ValueTask<TContract> SaveAsync(TContract entity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return _envelopeRepository.WriteAsync(entity, cancellationToken);
    }

    public ValueTask<IReadOnlyList<TContract>> SaveManyAsync(
        IEnumerable<TContract> entities,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entities);
        return _envelopeRepository.WriteManyAsync(entities, cancellationToken);
    }

    private async IAsyncEnumerable<TContract> QueryInternalAsync(
        Expression<Func<TContract, bool>> expression,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        QueryAccess<TContract>.Filter(_services, expression, returnsRows: true);
        var predicate = SearchPredicateCompiler<TContract>.Compile(expression);
        await foreach (var envelope in _envelopeRepository.EnumerateAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var entity) || entity is null)
            {
                throw new InvalidOperationException("Envelope does not contain an object instance.");
            }
            if (!predicate(entity))
            {
                continue;
            }

            StoredContractEnvelopeAccessor<TContract>.SetEnvelope(entity, envelope);
            yield return entity;
        }
    }

    private async IAsyncEnumerable<TImplementation> QueryInternalAsync<TImplementation>(
        Expression<Func<TImplementation, bool>> expression,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where TImplementation : class, TContract
    {
        QueryAccess<TContract>.Filter(_services, expression, returnsRows: true);
        var predicate = SearchPredicateCompiler<TImplementation>.Compile(expression);
        await foreach (var envelope in _envelopeRepository
            .EnumerateByImplementationTypeAsync<TImplementation>(cancellationToken)
            .ConfigureAwait(false))
        {
            if (!StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var entity) || entity is null)
            {
                throw new InvalidOperationException("Envelope does not contain an object instance.");
            }
            if (!ContractInstance<TContract>.TryRead<TImplementation>(entity, out var implementation)) continue;
            if (!predicate(implementation))
            {
                continue;
            }

            StoredContractEnvelopeAccessor<TContract>.SetEnvelope(implementation, envelope);
            yield return implementation;
        }
    }

    private async IAsyncEnumerable<TContract> QueryByStorageKeyInternalAsync(
        string storageKey,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        QueryAccess<TContract>.Read(_services);
        await foreach (var envelope in _envelopeRepository.GetAsync(storageKey, cancellationToken).ConfigureAwait(false))
        {
            if (!StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var entity) || entity is null)
            {
                throw new InvalidOperationException("Envelope does not contain an object instance.");
            }
            StoredContractEnvelopeAccessor<TContract>.SetEnvelope(entity, envelope);
            yield return entity;
        }
    }
}
