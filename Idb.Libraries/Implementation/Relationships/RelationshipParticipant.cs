using Idb.Core.Abstractions.Indexes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Indexes;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Indexes;

namespace Idb.Libraries.Implementation.Relationships;

// Capabilities must come from the actual repository selected by the application.
// Never resolve an internal index by name behind a policy, replica or transport wrapper.
internal interface IRelationshipParticipant<T> where T : class, IStoredContract<T>
{
    RelationshipEndpoint<T> Bind(string registration);
}

internal interface IRelationshipIndexProvider<T> where T : class, IStoredContract<T>
{
    IEnvelopeRepository<T> Owner { get; }
    SearchIndexStore<T>? AvailableIndexes { get; }
    RelationshipPublication<T>? Publication { get; }
}

internal static class RelationshipIndexManagerFactory
{
    internal static IIndexManager<T> Create<T>(
        IEnvelopeRepository<T> repository, StoragePolicy policy, RelationshipPublication<T>? publication,
        IPropertyIndexFactory factory)
        where T : class, IStoredContract<T>
    {
        if (publication is not null && publication.Owns(repository))
            publication.IndexFactory = factory;
        return SearchIndexMetadata.HasIndexes(typeof(T))
            ? new SearchIndexManager<T>(repository, policy, publication, factory)
            : new PassthroughIndexManager<T>(repository, publication);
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
    private readonly IRelationshipIndexProvider<T> _indexes;
    internal StoragePolicy StoragePolicy { get; }
    internal IEnvelopeRepository<T> Envelopes => _indexes.Owner;
    internal IRelationshipFileSource<T>? File { get; }
    internal RelationshipPublication<T>? Publication => _indexes.Publication;
    internal SearchIndexStore<T>? Indexes => Publication is null ? null : _indexes.AvailableIndexes;

    internal RelationshipEndpoint(IRelationshipIndexProvider<T> indexes, StoragePolicy policy)
    {
        StoragePolicy = policy;
        _indexes = indexes;
        File = indexes.Owner as IRelationshipFileSource<T>;
        if (File is null && (Publication is null || indexes.Owner is not ICachedEnvelopeSource<T> { IsolatesCachedReads: true }))
            throw new NotSupportedException("The selected store cannot supply stable isolated relationship reads.");
    }

    internal long? Capture()
    {
        Publication?.EnsureReadable();
        return Publication is null ? 0 : Publication.Capture();
    }
}
