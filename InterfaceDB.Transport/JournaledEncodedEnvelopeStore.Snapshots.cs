using Idb.Storage.Abstractions.Records;

namespace Idb.Transport;

public sealed partial class JournaledEncodedEnvelopeStore<TRecord, TCheckpoint> : ICommittedReadSource
{
    public IEncodedEnvelopeStore? TryOpenCommittedRead()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_store is not IJournalSnapshotSource<TRecord> source) return null;
        // Sample before pinning. A racing commit either still owns _gate or
        // changes this stamp before a reader can use the live partition index.
        var version = Volatile.Read(ref _indexVersion);
        return new CommittedRead(this, source.OpenReadSnapshot(), version);
    }

    private sealed class CommittedRead(JournaledEncodedEnvelopeStore<TRecord, TCheckpoint> owner,
        IJournalReadSnapshot<TRecord> view, long version) : IEncodedEnvelopeStore
    {
        private sealed record Inventory(string Partition, bool SharedOnly, string[] Keys);
        private Inventory? _inventory;

        public EncodedStoreCapabilities Capabilities => EncodedStoreCapabilities.Read | EncodedStoreCapabilities.GetMany
            | EncodedStoreCapabilities.Enumerate | EncodedStoreCapabilities.DurableCommits;

        public ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref owner._disposed) != 0, owner);
            cancellationToken.ThrowIfCancellationRequested();
            view.ThrowIfUnavailable();
            var owned = owner.SnapshotRequest(request);
            return owned.Command switch
            {
                EncodedStoreCommand.Get => owner.ReadOneAsync(view, owned.Key!, cancellationToken),
                EncodedStoreCommand.GetMany => owner.ReadManyAsync(view, owned.Keys!, cancellationToken),
                EncodedStoreCommand.Changes => owner.ReadChangesAsync(view, owned, cancellationToken),
                EncodedStoreCommand.Enumerate => EnumerateAsync(owned, cancellationToken),
                EncodedStoreCommand.Ping => ValueTask.FromResult(new EncodedStoreResponse()),
                _ => throw new EncodedStoreRequestRejectedException(RemoteErrorCode.InvalidRequest, "A committed view is read-only.")
            };
        }

        private ValueTask<EncodedStoreResponse> EnumerateAsync(EncodedStoreRequest request, CancellationToken token)
        {
            var partition = request.Partition;
            var sharedOnly = request.UnpartitionedOnly && partition.Length == 0;
            var inventory = Volatile.Read(ref _inventory);
            if (inventory is null || inventory.Partition != partition || inventory.SharedOnly != sharedOnly)
            {
                // Reuse the current index only if immediately available and
                // still valid for this view. Never keep its gate during I/O.
                (string[] Keys, int Start)? page = null;
                if (owner._gate.Wait(0))
                {
                    try
                    {
                        if (version == owner._indexVersion)
                            page = owner.SelectLivePage(request.PageSize, request.AfterKey, partition, sharedOnly, request.Traversal, token);
                    }
                    finally { owner._gate.Release(); }
                }
                if (page is { } current)
                    return owner.ReadPageAsync(view, current.Keys, current.Start, request.PageSize, request.Traversal, token);
                // A later publication cannot change this inventory. Sort once
                // for all remaining pages, even when another key is deleted.
                inventory = new(partition, sharedOnly, owner.SelectKeys(view.GetKeysSnapshot(), partition, sharedOnly, token));
                Volatile.Write(ref _inventory, inventory);
            }
            return owner.ReadPageAsync(view, inventory.Keys, FirstAfter(inventory.Keys, request.AfterKey),
                request.PageSize, request.Traversal, token);
        }

        public ValueTask DisposeAsync()
        {
            view.Dispose();
            _inventory = null;
            return ValueTask.CompletedTask;
        }
    }
}
