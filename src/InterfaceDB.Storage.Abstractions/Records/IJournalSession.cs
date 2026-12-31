using InterfaceDB.Engine.Storage.Transactions;

namespace InterfaceDB.Engine.Storage.Records;

/// <summary>
/// The change journal and its records share an atomic commit. Inventory is a local metadata
/// snapshot used to seed the partition index. No decoded values or policy decisions cross it.
/// </summary>
public interface IJournalSession<TCheckpoint> : IAsyncDisposable, IRecordReader,
    IAtomicBatchSource<IAtomicRecordBatch>, ICheckpointStore<TCheckpoint>
{
    int Count { get; }
    IReadOnlyList<string> GetKeysSnapshot();
}

/// <summary>
/// Exclusive, durable journal owner with bounded physical reads. A successful batch
/// commit must durably publish its data and journal together. Under the owner's gate
/// the size check must cover all requested keys and payloads, without materializing
/// them. Unpack transfers the reader's bytes without decoding the stored object.
/// </summary>
public interface IDurableWindowedJournal<TRecord, TCheckpoint> :
    IJournalSession<TCheckpoint>, IJournalReadWindow<TRecord>
{
    (string Key, byte[] Payload) Unpack(TRecord record);

    /// <summary>True only for an explicit capacity refusal before any bytes could be
    /// committed. Unknown errors, cancellation, I/O and post-submit failures are never safe to retry.</summary>
    bool IsCapacityRejection(Exception error) => false;
}

/// <summary>Checks the entire encoded size before a bounded read. A caller must
/// use the same stable view for planning and reading all parts of the window.</summary>
public interface IJournalReadWindow<TRecord> : IRecordReader, IBatchRecordReader<TRecord>
{
    bool FitsReadWindow(ReadOnlySpan<string> keys, int byteBudget, CancellationToken token);
}

/// <summary>Optional capability for journals with atomic publication. Opening a
/// view must not wait for a pending durable write. The entire committed generation,
/// including missing keys, metadata and change history, remains visible until disposal.
/// Independent views and Unpack must be safe alongside other views and the writer.
/// A failed or uncertain store must fail reads, including reads of older locations.</summary>
public interface IJournalSnapshotSource<TRecord>
{
    IJournalReadSnapshot<TRecord> OpenReadSnapshot();
}

/// <summary>A read-only view with an independent lifetime. Returned payloads are
/// owned by the caller. Dispose immediately after the last operation has settled.</summary>
public interface IJournalReadSnapshot<TRecord> : IJournalReadWindow<TRecord>, IDisposable
{
    void ThrowIfUnavailable();
    IReadOnlyList<string> GetKeysSnapshot();
}

/// <summary>
/// Optional journal read for a complete window under the owner's gate or a pinned view. Resolve the
/// keys against one snapshot and check the same byte budget as FitsReadWindow
/// before materializing any payload. Charge 8 bytes plus the UTF-8 key length and
/// the encoded payload length for every occurrence. Return null to use the ordinary
/// read path, including when a key is absent or the complete window cannot fit.
/// </summary>
/// <remarks>
/// A successful result contains one record per key, in request order. Repeated keys
/// have independent payloads. Cancellation, corruption and I/O failures propagate.
/// </remarks>
public interface IOrderedJournalWindow<TRecord>
{
    ValueTask<IReadOnlyList<TRecord>?> TryReadCompleteWindowAsync(
        ReadOnlyMemory<string> keys, int byteBudget, CancellationToken cancellationToken);
}
