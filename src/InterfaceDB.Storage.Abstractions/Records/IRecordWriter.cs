namespace Idb.Storage.Abstractions.Records;

/// <summary>One durable mutation. The caller relinquishes the payload and must never mutate it after handoff.</summary>
public interface IRecordWriter
{
    ValueTask SaveOwnedAsync(string key, byte[] payload, CancellationToken cancellationToken = default);
    ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken = default);
}

/// <summary>
/// A single-store atomic unit. Disposing an uncommitted batch cancels staged work.
/// An error during commit may leave the outcome unknown. Do not automatically retry it.
/// </summary>
public interface IAtomicRecordBatch : IAsyncDisposable
{
    /// <summary>The caller may reuse the buffer after the call completes.</summary>
    ValueTask SaveAsync(string key, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default);
    ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken = default);
    ValueTask CommitAsync(CancellationToken cancellationToken = default);
}

/// <summary>For freshly serialized buffers. This capability is restricted to the owning provider session.</summary>
public interface IOwnedRecordBatch : IAtomicRecordBatch
{
    ValueTask SaveOwnedAsync(string key, byte[] payload, CancellationToken cancellationToken = default);
}

public interface IAtomicBatchSource<TBatch> where TBatch : IAtomicRecordBatch
{
    ValueTask<TBatch> BeginBatchAsync(CancellationToken cancellationToken = default);
}

public interface ICheckpointStore<TResult>
{
    ValueTask<TResult> CheckpointAsync(CancellationToken cancellationToken = default);
}
