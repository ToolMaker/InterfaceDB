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
        var change = new Mutation(key, payload);
        return _admission is null ? _puts.SaveAsync(change, cancellationToken)
            : SaveWithAdmissionAsync(_admission, change, cancellationToken);
    }

    private async ValueTask SaveWithAdmissionAsync(IBlockAdmission admission, Mutation change, CancellationToken token)
    {
        await admission.EnterWriteAsync(token).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable();
            await _puts.SaveAsync(change, token).ConfigureAwait(false);
        }
        finally { admission.LeaveWrite(); }
    }

    public async ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        ValidateMutation(key, null);
        if (_admission is not null) await _admission.EnterWriteAsync(cancellationToken).ConfigureAwait(false);
        try
        {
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
        finally { _admission?.LeaveWrite(); }
    }

    async ValueTask IMutationTarget.CommitAsync(Mutation[] mutations, CancellationToken token)
    {
        if (_admission is not null) await _admission.EnterWriteAsync(token).ConfigureAwait(false);
        try
        {
            await _writer.WaitAsync(token).ConfigureAwait(false);
            try { CommitLocked(mutations, token); }
            finally { _writer.Release(); }
        }
        finally { _admission?.LeaveWrite(); }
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
