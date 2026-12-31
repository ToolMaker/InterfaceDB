using System.Buffers;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Transactions;
using static InterfaceDB.Engine.Storage.Records.Mutation;

namespace InterfaceDB.Engine.Storage.Titan;

/// <summary>
/// The transport owns this session exclusively. The batch commits both the
/// opaque record bytes and their change journal as a single durable block group.
/// </summary>
public sealed partial class BlockStore : IDurableWindowedJournal<BlockRecord, long>, IOrderedJournalWindow<BlockRecord>,
    IVerifiedJournalReader, IJournalPayloadLengths
{
    bool IJournalPayloadLengths.TryGetPayloadLength(string key, out int bytes)
    {
        lock (_sync)
        {
            ThrowIfUnavailable();
            var found = _index.TryGetValue(key, out var entry);
            bytes = entry.Length;
            return found;
        }
    }

    ValueTask<byte[]?> IVerifiedJournalReader.ReadVerifiedAsync(string key, byte[] candidate, CancellationToken token)
        => GetAsync(key, null, token, candidate);

    private static long WindowBytes(string key, Location entry) => 8L + Utf8.GetByteCount(key) + entry.Length;

    // Requests larger than the page cache keep the physically sorted path. Charging
    // every page visit, even repeated visits, gives a conservative working-set bound.
    ValueTask<IReadOnlyList<BlockRecord>?> IOrderedJournalWindow<BlockRecord>.TryReadCompleteWindowAsync(
        ReadOnlyMemory<string> keys, int byteBudget, CancellationToken cancellationToken)
        => ReadCompleteWindowAsync(keys, byteBudget, null, cancellationToken);

    private async ValueTask<IReadOnlyList<BlockRecord>?> ReadCompleteWindowAsync(
        ReadOnlyMemory<string> keys, int byteBudget, ReadSnapshot? snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        snapshot?.ThrowIfUnavailable();
        var pages = _options.CacheBytes / _options.BlockSize;
        if (keys.Length > pages || byteBudget < 0) return null;

        if (_admission is not null) await _admission.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var read = await _reads.EnterAsync(cancellationToken).ConfigureAwait(false);
        var selected = ArrayPool<(string Key, Location Position)>.Shared.Rent(keys.Length);
        try
        {
            lock (_sync)
            {
                ThrowIfUnavailable();
                for (int i = 0; i < keys.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = keys.Span[i];
                    ArgumentException.ThrowIfNullOrWhiteSpace(key);
                    if (!Locate(key, snapshot, out var entry)) return null;
                    var size = WindowBytes(key, entry);
                    if (size > byteBudget) return null;
                    byteBudget -= (int)size;
                    var visits = (entry.Offset % PageCapacity + (long)entry.Length + PageCapacity - 1) / PageCapacity;
                    if (visits > pages) return null;
                    pages -= (int)visits;
                    selected[i] = (key, entry);
                }
            }

            // The read lease pins the append-only file. Do not look up any key a
            // second time or hold the publication lock during physical I/O.
            var result = new BlockRecord[keys.Length];
            var window = new PageReadCursor();
            for (int i = 0; i < keys.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (key, position) = selected[i];
                result[i] = new(key, ReadPayload(position, cancellationToken, window));
            }
            ThrowIfFaulted();
            return result;
        }
        finally
        {
            ArrayPool<(string Key, Location Position)>.Shared.Return(selected, clearArray: true);
        }
    }

    int IJournalSession<long>.Count
    {
        get { lock (_sync) { ThrowIfUnavailable(); return _index.Count; } }
    }

    IReadOnlyList<string> IJournalSession<long>.GetKeysSnapshot()
    {
        lock (_sync)
        {
            ThrowIfUnavailable();
            return _index.Keys.ToArray();
        }
    }

    (string Key, byte[] Payload) IDurableWindowedJournal<BlockRecord, long>.Unpack(BlockRecord record)
        => (record.Key, record.Payload);

    bool IDurableWindowedJournal<BlockRecord, long>.IsCapacityRejection(Exception error)
        => error is BlockStoreAdmissionException && Volatile.Read(ref _fault) is null;

    bool IJournalReadWindow<BlockRecord>.FitsReadWindow(
        ReadOnlySpan<string> keys, int byteBudget, CancellationToken token)
        => FitsReadWindow(keys, byteBudget, null, token);

    private bool FitsReadWindow(ReadOnlySpan<string> keys, int byteBudget, ReadSnapshot? snapshot,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        snapshot?.ThrowIfUnavailable();
        lock (_sync)
        {
            ThrowIfUnavailable();
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested();
                if (!Locate(key, snapshot, out var entry)) continue;
                var size = WindowBytes(key, entry);
                if (size > byteBudget) return false;
                byteBudget -= (int)size;
            }
            return byteBudget >= 0;
        }
    }

    async ValueTask<IAtomicRecordBatch> IAtomicBatchSource<IAtomicRecordBatch>.BeginBatchAsync(CancellationToken cancellationToken)
        => await BeginBatchAsync(cancellationToken).ConfigureAwait(false);

    // Each committed group already crossed its durability barrier. There are
    // no dirty pages. Serialize with publication and return that high-water mark.
    async ValueTask<long> ICheckpointStore<long>.CheckpointAsync(CancellationToken cancellationToken)
    {
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable();
            return _sequence;
        }
        finally { _writer.Release(); }
    }
}
