namespace Idb.Storage.Abstractions.Records;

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
