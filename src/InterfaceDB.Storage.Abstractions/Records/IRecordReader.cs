// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Records;

/// <summary>Read committed encoded bytes by physical key. Missing records return null.</summary>
public interface IRecordReader
{
    ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default);
    ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken = default);
}

/// <summary>
/// Read distinct keys in physical order. Omit misses, return each hit once and transfer owned
/// payloads to the caller. The provider's native record shape avoids a second array or byte copy.
/// </summary>
public interface IBatchRecordReader<TRecord>
{
    ValueTask<IReadOnlyList<TRecord>> ReadManyAsync(
        IReadOnlyList<string> keys, CancellationToken cancellationToken = default);
}

/// <summary>
/// Capture membership once. Release engine reservations before yielding. If a protected reader is
/// supplied, every window must go through that reader instead of bypassing verification.
/// </summary>
public interface IRecordScan<TRecord>
{
    IAsyncEnumerable<TRecord> StreamAllAsync(CancellationToken cancellationToken = default);
    IAsyncEnumerable<IReadOnlyList<TRecord>> StreamBatchesAsync(CancellationToken cancellationToken,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyList<TRecord>>>? readWindow = null);
}

public readonly record struct KeyInventory(IReadOnlyList<string> Keys, int MaximumFrameBytes);

public interface IKeyInventory
{
    ValueTask<int> CountAsync(CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<string>> GetKeysSnapshotAsync(CancellationToken cancellationToken = default);
    ValueTask<KeyInventory> GetKeyInventoryAsync(CancellationToken cancellationToken = default);
}
