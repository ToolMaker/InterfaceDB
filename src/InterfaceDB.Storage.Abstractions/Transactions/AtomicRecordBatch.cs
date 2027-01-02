// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Transactions;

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
