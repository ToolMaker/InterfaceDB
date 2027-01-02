// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Records;

namespace InterfaceDB.Engine.Storage.Resident;

internal sealed partial class ResidentStore<TRecord, TCheckpoint> : IResidentStore, IStorageCommitBarrier, IMutationTarget,
    IDurableWindowedJournal<ResidentRecord, TCheckpoint>, IOrderedJournalWindow<ResidentRecord>,
    IVerifiedJournalReader
{
    private readonly IDurableWindowedJournal<TRecord, TCheckpoint> _backing;
    public StorageCommitInfo? CommitInfo => _backing.CommitInfo;
    private readonly IJournalSnapshotSource<TRecord> _snapshots;
    private readonly ResidentLimits _limits;
    private readonly ResidentOptions _options;
    private readonly ResidentCommitQueue _commits;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly object _lifetime = new();
    private ResidentRoot? _root;
    private Exception? _fault;
    private volatile bool _closing;
    private Task? _close;
    private int _pins;

    internal ResidentStore(IDurableWindowedJournal<TRecord, TCheckpoint> backing,
        IJournalSnapshotSource<TRecord> snapshots, ResidentRoot initial,
        ResidentLimits limits, ResidentOptions options)
    {
        (_backing, _root, _limits, _options) = (backing, initial, limits, options);
        _snapshots = snapshots;
        _commits = new(options, limits, CommitGroupAsync);
        _references = Capture();
    }

    private void CheckOutcome()
    {
        if (Volatile.Read(ref _fault) is { } error)
            throw new IOException("The storage session failed. Reopen to determine the durable state.", error);
    }

    public void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(_closing, this);
        CheckOutcome();
    }

    private ResidentRoot Current
    {
        get
        {
            ThrowIfUnavailable();
            return Volatile.Read(ref _root) ?? throw new ObjectDisposedException(nameof(ResidentStore<TRecord, TCheckpoint>));
        }
    }

    public ResidentStatistics Statistics
    {
        get
        {
            var root = Current;
            return new(root.Records.Count, root.References, root.Bytes, root.Publications, root.Transactions,
                root.SharedPublications, Volatile.Read(ref _pins), _commits.Pending);
        }
    }

    public (string Key, byte[] Payload) Unpack(ResidentRecord record) => (record.Key, record.Payload);

    public bool IsCapacityRejection(Exception error)
        => error is ResidentAdmissionException && Volatile.Read(ref _fault) is null;

    // The transport can reuse a decoded journal on an exact match only. For this
    // capability consult the durable provider, never just its resident counterpart.
    async ValueTask<byte[]?> IVerifiedJournalReader.ReadVerifiedAsync(
        string key, byte[] candidate, CancellationToken token)
    {
        // This synchronous ownership boundary is used by the journal writer.
        // A reader using the last public snapshot slot cannot block a commit.
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var root = Current;
            return await _references!.VerifyAsync(root, key, candidate, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            Interlocked.CompareExchange(ref _fault, error, null);
            throw;
        }
        finally { _writer.Release(); }
    }

    public async ValueTask FlushCommitsAsync(CancellationToken cancellationToken = default)
        => _ = await CheckpointAsync(cancellationToken).ConfigureAwait(false);

    public async ValueTask<TCheckpoint> CheckpointAsync(CancellationToken cancellationToken = default)
    {
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable();
            try { return await _backing.CheckpointAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Interlocked.CompareExchange(ref _fault, error, null);
                throw;
            }
        }
        finally { _writer.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifetime)
        {
            _closing = true;
            return new(_close ??= CloseAsync());
        }
    }

    private async Task CloseAsync()
    {
        await _commits.StopAsync().ConfigureAwait(false);
        await _writer.WaitAsync().ConfigureAwait(false);
        try
        {
            try { Publish(null); }
            finally { await _backing.DisposeAsync().ConfigureAwait(false); }
        }
        finally { _writer.Release(); }
    }
}
