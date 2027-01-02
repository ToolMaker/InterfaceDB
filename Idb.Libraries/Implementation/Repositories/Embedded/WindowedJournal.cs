// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Transactions;

namespace InterfaceDB.Repositories.Adapters.Embedded;

/// <summary>
/// Adapts an exclusively owned record session. The provider publishes its journal
/// index at the same boundary as its records. A failed commit invalidates even
/// readers pinned before the failure, until the session is reopened.
/// </summary>
internal sealed class WindowedJournal<TRecord, TCheckpoint> :
    IDurableWindowedJournal<TRecord, TCheckpoint>, IVerifiedJournalReader, IJournalSnapshotSource<TRecord>,
    IJournalPayloadLengths
{
    private readonly IJournalRecordSession<TRecord, TCheckpoint> _session;
    private readonly IJournalReadIndex<TRecord> _index;
    private readonly Action _check;
    private volatile bool _uncertain;

    public Engine.Storage.StorageCommitInfo? CommitInfo => _session.CommitInfo;
    public JournalWriteLimits? WriteLimits { get; private init; }

    private WindowedJournal(IJournalRecordSession<TRecord, TCheckpoint> session, IJournalReadIndex<TRecord> index)
        => (_session, _index, _check) = (session, index, RequireAvailable);

    // Existing storage assemblies call this two-parameter entry point directly.
    internal static ValueTask<IDurableWindowedJournal<TRecord, TCheckpoint>> OpenAsync(
        IJournalRecordSession<TRecord, TCheckpoint> session, CancellationToken token)
        => OpenAsync(session, token, null);

    internal static async ValueTask<IDurableWindowedJournal<TRecord, TCheckpoint>> OpenAsync(
        IJournalRecordSession<TRecord, TCheckpoint> session, CancellationToken token, JournalWriteLimits? limits)
    {
        try
        {
            var index = await session.OpenJournalIndexAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new WindowedJournal<TRecord, TCheckpoint>(session, index) { WriteLimits = limits };
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void RequireAvailable()
    {
        _session.ThrowIfUnavailable();
        if (_uncertain) throw new IOException("The journal outcome is uncertain. Reopen the store before continuing.");
    }

    public int Count { get { RequireAvailable(); return _index.Count; } }

    bool IJournalPayloadLengths.TryGetPayloadLength(string key, out int bytes)
    {
        RequireAvailable();
        if (_index is IJournalPayloadLengths sizes) return sizes.TryGetPayloadLength(key, out bytes);
        bytes = default;
        return false;
    }

    public IJournalReadSnapshot<TRecord> OpenReadSnapshot() => _index.OpenReadSnapshot(_check);

    public IReadOnlyList<string> GetKeysSnapshot()
    {
        RequireAvailable();
        return _index.GetKeysSnapshot();
    }

    public bool FitsReadWindow(ReadOnlySpan<string> keys, int byteBudget, CancellationToken token)
    {
        RequireAvailable();
        return _index.FitsReadWindow(keys, byteBudget, token);
    }

    public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
    {
        RequireAvailable();
        return _session.GetAsync(key, cancellationToken);
    }

    public ValueTask<byte[]?> ReadVerifiedAsync(string key, byte[] candidate, CancellationToken token)
    {
        RequireAvailable();
        return _session.ReadVerifiedAsync(key, candidate, token);
    }

    public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken)
    {
        RequireAvailable();
        return _session.ContainsKeyAsync(key, cancellationToken);
    }

    public ValueTask<IReadOnlyList<TRecord>> ReadManyAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        RequireAvailable();
        return _session.ReadManyAsync(keys, cancellationToken);
    }

    public (string Key, byte[] Payload) Unpack(TRecord record) => _session.Unpack(record);

    public ValueTask<TCheckpoint> CheckpointAsync(CancellationToken cancellationToken)
    {
        RequireAvailable();
        return _session.CheckpointAsync(cancellationToken);
    }

    public async ValueTask<IAtomicRecordBatch> BeginBatchAsync(CancellationToken cancellationToken)
    {
        RequireAvailable();
        return new Batch(this, await _session.BeginBatchAsync(cancellationToken).ConfigureAwait(false));
    }

    public bool IsCapacityRejection(Exception error) => error is CapacityRefusal;
    public ValueTask DisposeAsync() => _session.DisposeAsync();

    private sealed class CapacityRefusal(Exception cause) : InvalidOperationException(
        "The provider rejected the journal batch before publication.", cause);

    private sealed class Batch(WindowedJournal<TRecord, TCheckpoint> owner, IOwnedRecordBatch inner)
        : IImmutableJournalBatch
    {
        private bool _completed;

        private void RequireActive()
        {
            if (_completed) throw new InvalidOperationException("The journal batch has ended.");
            owner.RequireAvailable();
        }

        public ValueTask SaveAsync(string key, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
            => StageAsync(key, payload, null, cancellationToken);

        public ValueTask SaveJournalAsync(string key, byte[] snapshot, CancellationToken token)
            => StageAsync(key, snapshot, snapshot, token);

        private async ValueTask StageAsync(string key, ReadOnlyMemory<byte> payload, byte[]? immutable, CancellationToken token)
        {
            RequireActive();
            try
            {
                if (immutable is null) await inner.SaveAsync(key, payload, token).ConfigureAwait(false);
                else await inner.SaveOwnedAsync(key, immutable, token).ConfigureAwait(false);
            }
            catch (Exception error) when (owner._session.IsCapacityRejection(error, staging: true))
            {
                throw new CapacityRefusal(error);
            }
        }

        public async ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken)
        {
            RequireActive();
            bool existed;
            try { existed = await inner.DeleteAsync(key, cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (owner._session.IsCapacityRejection(error, staging: true))
            {
                throw new CapacityRefusal(error);
            }
            return existed;
        }

        public async ValueTask CommitAsync(CancellationToken cancellationToken)
        {
            RequireActive();
            cancellationToken.ThrowIfCancellationRequested();
            _completed = true;
            try
            {
                await inner.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (owner._session.IsCapacityRejection(error, staging: false))
            {
                throw new CapacityRefusal(error);
            }
            catch
            {
                // Only a definitive capacity rejection can leave the session usable.
                owner._uncertain = true;
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            _completed = true;
            return inner.DisposeAsync();
        }
    }
}
