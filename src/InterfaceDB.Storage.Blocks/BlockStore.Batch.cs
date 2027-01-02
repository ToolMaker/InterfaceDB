// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Transactions;

namespace InterfaceDB.Engine.Storage.Titan;

public sealed partial class BlockStore : IMutationTarget
{
    int IMutationTarget.BatchRecordLimit => _options.MaximumBatchRecords;
    int IMutationTarget.BatchByteLimit => _options.MaximumBatchBytes;
    void IMutationTarget.ValidateMutation(string key, int? length) => ValidateMutation(key, length);
    StorageAdmissionException IMutationTarget.Reject(string reason) => new BlockStoreAdmissionException(reason);

    public ValueTask<IOwnedRecordBatch> BeginBatchAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfUnavailable();
        return ValueTask.FromResult<IOwnedRecordBatch>(new MutationBatch(this));
    }

    public ValueTask SaveOwnedAsync(string key, byte[] payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ValidateMutation(key, payload.Length);
        ThrowIfUnavailable();
        return _puts.SaveAsync(new Mutation(key, payload), cancellationToken);
    }

    public async ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        ValidateMutation(key, null);
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable();
            if (!_index.ContainsKey(key)) return false;
            CommitLocked([new(key, null)], cancellationToken);
            return true;
        }
        finally { _writer.Release(); }
    }

    async ValueTask IMutationTarget.CommitAsync(Mutation[] mutations, CancellationToken token)
    {
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try { CommitLocked(mutations, token); }
        finally { _writer.Release(); }
    }

    private void CommitPuts(Mutation[] changes, CancellationToken token)
    {
        CommitLocked(changes, token);
        if (changes.Length > 1)
        {
            Interlocked.Add(ref _combinedPuts, changes.Length);
            Interlocked.Increment(ref _sharedFlushes);
        }
    }
}
