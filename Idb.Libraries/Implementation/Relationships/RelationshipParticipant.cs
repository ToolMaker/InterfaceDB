// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Repositories.Envelopes;

namespace InterfaceDB.Repositories.Relationships;

// Capabilities must come from the actual repository selected by the application.
// Never resolve an internal index by name behind a policy, replica or transport wrapper.
internal interface IRelationshipParticipant<T> where T : class, IStoredContract<T>
{
    RelationshipEndpoint<T> Bind(string registration);
}

// Only actual endpoints can opt in. Query through the registered repository to preserve
// its approved projections, synchronization and permission checks.
internal interface IRelationshipSnapshotSource<T> : IRepository<T>, ISearchContext<T>
    where T : class, IStoredContract<T>
{
    ValueTask<string> GetRelationshipIdentityAsync(CancellationToken token);
}

internal interface IRelationshipIndexProvider<T> where T : class, IStoredContract<T>
{
    IEnvelopeRepository<T> Owner { get; }
    ITypedSearchIndex<T>? AvailableIndexes { get; }
    RelationshipPublication<T>? Publication { get; }
    ValueTask<bool> RepairRelationshipAsync(IReadOnlyCollection<string> keys, long stamp, int attempt, CancellationToken token)
        => ValueTask.FromResult(false);
}

internal static class RelationshipIndexManagerFactory
{
    internal static IIndexManager<T> Create<T>(
        IEnvelopeRepository<T> repository, StoragePolicy policy, RelationshipPublication<T>? publication,
        SearchIndexServices factory)
        where T : class, IStoredContract<T>
    {
        if (publication is not null && publication.Owns(repository))
            publication.IndexFactory = factory;
        return SearchIndexMetadata.HasIndexes(typeof(T))
            ? new SearchIndexManager<T>(repository, policy, publication, factory)
            : new PassthroughIndexManager<T>(repository, publication, factory);
    }
}

internal interface IRelationshipFileLease
{
    string Root { get; }
    ValueTask<IAsyncDisposable> AcquireReadAsync(CancellationToken cancellationToken);
}

// Only endpoints sharing the reader's and writer's actual coordinator can
// promise to exclude writers during capture. A custom bypass must opt out.
internal interface ICoordinatedFileAccess
{
    IFileWriteCoordinator Coordinator { get; }
}

internal interface IRelationshipFileSource<T> : ICommittedEnvelopeSnapshotSource<T>, ICommittedEnvelopeInventory<T>
    where T : class, IStoredContract<T>
{
    IRelationshipFileLease ReadLease { get; }
}

internal sealed class RelationshipEndpoint<T> where T : class, IStoredContract<T>
{
    private readonly IRelationshipIndexProvider<T>? _indexes;
    internal RelationshipSnapshot<T>? Remote { get; }
    internal StoragePolicy StoragePolicy { get; }
    internal IEnvelopeRepository<T> Envelopes => _indexes?.Owner
        ?? throw new InvalidOperationException("A remote endpoint has no local envelope owner.");
    internal IRelationshipFileSource<T>? File { get; }
    internal RelationshipPublication<T>? Publication => _indexes?.Publication;
    internal ITypedSearchIndex<T>? Indexes => Publication is null ? null : _indexes?.AvailableIndexes;

    internal RelationshipEndpoint(RelationshipSnapshot<T> source)
        => (Remote, StoragePolicy) = (source, StoragePolicy.Default);

    internal RelationshipEndpoint(IRelationshipIndexProvider<T> indexes, StoragePolicy policy)
    {
        StoragePolicy = policy;
        _indexes = indexes;
        File = indexes.Owner as IRelationshipFileSource<T>;
        if (File is null && (Publication is null || indexes.Owner is not ICachedEnvelopeSource<T> { IsolatesCachedReads: true }))
            throw new NotSupportedException("The selected store cannot supply stable isolated relationship reads.");
    }

    internal ValueTask<bool> RepairRelationshipAsync(IReadOnlyCollection<string> keys, long stamp, int attempt,
        CancellationToken token) => _indexes!.RepairRelationshipAsync(keys, stamp, attempt, token);

    internal long? Capture()
    {
        Publication?.EnsureReadable();
        return Publication is null ? 0 : Publication.Capture();
    }
}
