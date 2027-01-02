// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Engine.Indexes;

// Private to a single writer. Dropping this value discards an uncommitted change.
// The projection arrays transfer directly to the store on commit. No entity is retained.
internal readonly struct PreparedIndexMutation(object?[]? values, object?[] runtimeValues)
{
    internal static PreparedIndexMutation Delete => new(null, []);
    internal object?[]? Values { get; } = values;
    internal object?[]? RuntimeValues { get; } = runtimeValues;
    internal bool IsPrepared => RuntimeValues is not null;
}

/// <summary>One participant per typed store. Only committed changes may affect searches.</summary>
internal interface IIndexTransactionParticipant<T> where T : class, IStoredContract<T>
{
    PreparedIndexMutation Prepare(string physicalKey, T? row, object?[]? capturedValues, CancellationToken token = default);
    void ApplyCommitted(string physicalKey, T? row, long order, in PreparedIndexMutation mutation);

    // Callbacks from a writer that cannot expose its resolved values before commit.
    void ApplyCommitted(string physicalKey, T? row, long order, object?[]? capturedValues);

    // Storage may already be durable. Never retry a storage write to repair a derived index.
    void Invalidate(Exception failure);
}
