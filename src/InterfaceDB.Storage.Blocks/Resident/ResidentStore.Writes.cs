// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Transactions;

namespace InterfaceDB.Engine.Storage.Resident;

internal sealed partial class ResidentStore<TRecord, TCheckpoint>
{
    int IMutationTarget.BatchRecordLimit => _limits.MaximumBatchRecords;
    int IMutationTarget.BatchByteLimit => _limits.MaximumBatchBytes;
    StorageAdmissionException IMutationTarget.Reject(string reason) => new ResidentAdmissionException(reason);
    void IMutationTarget.ValidateMutation(string key, int? length) => Validate(key, length);

    private void Validate(string key, int? length)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key.Length > _limits.MaximumKeyBytes || Mutation.Utf8.GetByteCount(key) > _limits.MaximumKeyBytes ||
            length > _limits.MaximumRecordBytes)
            throw new ResidentAdmissionException("Record exceeds the configured key or payload limit.");
    }

    public ValueTask<IOwnedRecordBatch> BeginBatchAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfUnavailable();
        return ValueTask.FromResult<IOwnedRecordBatch>(new MutationBatch(this));
    }

    async ValueTask<IAtomicRecordBatch> IAtomicBatchSource<IAtomicRecordBatch>.BeginBatchAsync(CancellationToken token)
        => await BeginBatchAsync(token).ConfigureAwait(false);

    async ValueTask IMutationTarget.CommitAsync(Mutation[] mutations, CancellationToken token)
    {
        ThrowIfUnavailable();
        token.ThrowIfCancellationRequested();
        if (mutations.Length != 0) await _commits.EnqueueAsync(mutations, token).ConfigureAwait(false);
    }

    public async ValueTask SaveOwnedAsync(string key, byte[] payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ThrowIfUnavailable();
        Validate(key, payload.Length);
        await _commits.EnqueueAsync([new(key, payload)], cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        ThrowIfUnavailable();
        Validate(key, null);
        return _commits.EnqueueAsync([new(key, null)], cancellationToken);
    }

    private async ValueTask CommitGroupAsync(List<ResidentRequest> group)
    {
        await _writer.WaitAsync().ConfigureAwait(false);
        try
        {
            try { await SubmitAsync(group).ConfigureAwait(false); }
            catch (ResidentAdmissionException) when (group.Count > 1 && _fault is null)
            {
                // A physical bound (for example rewritten tree nodes) can be
                // tighter than the logical limits. Only a proven pre-write
                // refusal permits falling back to the original atomic units.
                foreach (var item in group)
                {
                    try { await SubmitAsync([item]).ConfigureAwait(false); }
                    catch (Exception error) { item.Completion.TrySetException(error); }
                }
            }
        }
        finally { _writer.Release(); }
    }

    private async ValueTask SubmitAsync(List<ResidentRequest> group)
    {
        while (true)
        {
            group.RemoveAll(static item =>
            {
                if (!item.Token.IsCancellationRequested) return false;
                item.Completion.TrySetCanceled(item.Token);
                return true;
            });
            if (group.Count == 0 || await TryPublishAsync(group).ConfigureAwait(false)) return;
            // The prior batch was discarded before submission. Each repeat
            // removes at least one cancelled request and preserves FIFO order.
        }
    }

    private static bool HasCancellation(List<ResidentRequest> group)
        => group.Exists(static item => item.Token.IsCancellationRequested);

    private async ValueTask<bool> TryPublishAsync(List<ResidentRequest> group)
    {
        CheckOutcome();
        var before = _root!;
        var rows = before.Records.ToBuilder();
        var bytes = before.Bytes;
        var references = before.References;
        var changed = 0;
        foreach (var request in group)
        {
            var any = false;
            foreach (var mutation in request.Mutations)
            {
                if (rows.TryGetValue(mutation.Key, out var old))
                {
                    bytes -= old.Charge;
                    if (old.Referenced) references--;
                }
                if (mutation.Payload is { } payload)
                {
                    var entry = new ResidentValue(mutation.Key, payload, _options.PayloadPolicy);
                    if (entry.Referenced) references++;
                    rows[mutation.Key] = entry;
                    bytes += entry.Charge;
                    any = true;
                }
                else if (old is not null)
                {
                    rows.Remove(mutation.Key);
                    any = true;
                }
            }
            // Honour the limit at each transaction boundary in FIFO order.
            if (bytes > _options.MaximumResidentBytes || rows.Count > _limits.MaximumRecords)
                throw ResidentRoot.TooLarge();
            if (any) changed++;
        }

        if (changed != 0)
        {
            var after = new ResidentRoot(rows.ToImmutable(), bytes, references, before.Publications + 1,
                before.Transactions + changed, before.SharedPublications + (changed > 1 ? 1 : 0));
            if (HasCancellation(group) || !await TryPersistAsync(group, before).ConfigureAwait(false))
                return false;
            try { Publish(after); }
            catch (Exception error)
            {
                // The durable commit succeeded. A failure to acquire or release
                // its read view can never be treated as a retryable refusal.
                Interlocked.CompareExchange(ref _fault, error, null);
                throw new IOException("Failed to publish the durable transaction. Reopen the store.", error);
            }
        }
        else if (HasCancellation(group)) return false;
        foreach (var request in group)
        {
            // Only a single delete exposes the boolean. Resolve it at its
            // serialized position. Independent peers cannot touch this key.
            var first = request.Mutations[0];
            request.Completion.TrySetResult(first.Payload is not null || before.Records.ContainsKey(first.Key));
        }
        return true;
    }

    private async ValueTask<bool> TryPersistAsync(List<ResidentRequest> group, ResidentRoot before)
    {
        bool acknowledged = false;
        try
        {
            await using var batch = await _backing.BeginBatchAsync().ConfigureAwait(false);
            foreach (var request in group)
                foreach (var (key, payload) in request.Mutations)
                {
                    if (payload is null)
                    {
                        if (before.Records.ContainsKey(key)) await batch.DeleteAsync(key).ConfigureAwait(false);
                    }
                    else if (batch is IImmutableJournalBatch immutable)
                        await immutable.SaveJournalAsync(key, payload, CancellationToken.None).ConfigureAwait(false);
                    else
                        await batch.SaveAsync(key, payload).ConfigureAwait(false);
                }
            // Staging cannot commit. A cancellation here discards the entire
            // staged unit, never a subset of its bytes. Once submitted, do not
            // pass a caller's token into the shared durability barrier.
            if (HasCancellation(group)) return false;
            await batch.CommitAsync().ConfigureAwait(false);
            acknowledged = true;
            return true;
        }
        catch (Exception error) when (!acknowledged && _backing.IsCapacityRejection(error))
        {
            throw new ResidentAdmissionException(error.Message);
        }
        catch (Exception error)
        {
            Interlocked.CompareExchange(ref _fault, error, null);
            throw new IOException("Journal write failed. Reopen to establish the durable outcome.", error);
        }
    }
}
