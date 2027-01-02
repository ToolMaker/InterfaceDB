// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Records;

/// <summary>One durable mutation. The caller relinquishes the payload and must never mutate it after handoff.</summary>
public interface IRecordWriter
{
    ValueTask SaveOwnedAsync(string key, byte[] payload, CancellationToken cancellationToken = default);
    ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken = default);
}

public interface ICheckpointStore<TResult>
{
    ValueTask<TResult> CheckpointAsync(CancellationToken cancellationToken = default);
}
