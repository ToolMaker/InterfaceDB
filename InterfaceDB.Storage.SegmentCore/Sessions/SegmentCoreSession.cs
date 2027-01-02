// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Maintenance;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Transactions;

namespace InterfaceDB.Engine.Storage.SegmentCore.Sessions;

internal interface ISegmentCoreSession : IEmbeddedStorageSession<SegmentCoreRecord>,
    IEmbeddedSessionState, IRetainedPayloadSource, ICheckpointStore<SegmentCoreCheckpointResult>
{
    SegmentCoreStatistics Statistics { get; }
    ValueTask<SegmentCoreIntegrityResult> VerifyIntegrityAsync(CancellationToken token);
    ValueTask<SegmentCoreBackupResult> BackupAsync(string directory, SegmentCoreBackupOptions? options, CancellationToken token);
    ValueTask<SegmentCoreCompactionResult> CompactAsync(SegmentCoreCompactionOptions options, CancellationToken token);
    ValueTask<CompactionEstimate> GetCompactionEstimateAsync(SegmentCoreCompactionOptions options, CancellationToken token);
}

// The dedicated journal exposes immutable reads, never compaction or direct mutations.
internal interface IWindowedJournalSession : IDurableWindowedJournal<SegmentCoreRecord, SegmentCoreCheckpointResult>,
    IJournalSnapshotSource<SegmentCoreRecord>;

internal sealed class SegmentCoreSessionFactory(ISegmentWindowReader? windowReader = null) :
    IStorageSessionFactory<SegmentCoreOptions, ISegmentCoreSession>,
    IStorageSessionFactory<SegmentCoreOptions, IWindowedJournalSession>
{
    internal static SegmentCoreSessionFactory Instance { get; } = new();

    public async ValueTask<ISegmentCoreSession> OpenAsync(string directory, SegmentCoreOptions options, CancellationToken cancellationToken = default)
        => new SegmentCoreSession(await SegmentCoreStore.OpenAsync(directory, options, cancellationToken)
            .ConfigureAwait(false), windowReader);

    async ValueTask<IWindowedJournalSession>
        IStorageSessionFactory<SegmentCoreOptions, IWindowedJournalSession>.OpenAsync(
            string directory, SegmentCoreOptions options, CancellationToken cancellationToken)
        => new SegmentCoreJournalSession(await SegmentCoreStore.OpenAsync(directory, options, cancellationToken)
            .ConfigureAwait(false), windowReader);
}

internal sealed class SegmentCoreSession(SegmentCoreStore store, ISegmentWindowReader? windowReader) : ISegmentCoreSession, IStorageCommitBarrier, IRecordPayloadComparer
{
    public ValueTask<bool> MatchesPayloadAsync(string key, byte[] candidate, CancellationToken token)
        => store.MatchesPayloadAsync(key, candidate, token);
    public StorageCommitInfo CommitInfo => store.CommitInfo;
    public ValueTask FlushCommitsAsync(CancellationToken cancellationToken = default)
        => store.FlushCommitsAsync(cancellationToken);
    public SegmentCoreStatistics Statistics => store.Statistics;
    public RetainedVersionStatistics RetentionStatistics => store.RetentionStatistics;
    public ValueTask<IRetainedPayloadLease> AcquireRetainedAsync(string key, CancellationToken token)
        => store.AcquireRetainedAsync(key, token);
    public void ThrowIfUnavailable() => store.ThrowIfUnavailable();
    public ValueTask DisposeAsync() => store.DisposeAsync();

    public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
        => store.GetAsync(key, cancellationToken);
    public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken)
        => store.ContainsKeyAsync(key, cancellationToken);
    public ValueTask<IReadOnlyList<SegmentCoreRecord>> ReadManyAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
        => store.ReadManyAsync(keys, cancellationToken, windowReader);
    public IAsyncEnumerable<SegmentCoreRecord> StreamAllAsync(CancellationToken cancellationToken)
        => store.StreamAllAsync(cancellationToken);
    public IAsyncEnumerable<IReadOnlyList<SegmentCoreRecord>> StreamBatchesAsync(CancellationToken cancellationToken,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyList<SegmentCoreRecord>>>? readWindow)
        // Always use the verification callback when supplied. Maintenance and generation
        // transfers stay on the store's built-in reader, outside this query session.
        => store.StreamBatchesAsync(cancellationToken, readWindow ?? (windowReader is null ? null : ReadManyAsync));

    public ValueTask SaveOwnedAsync(string key, byte[] payload, CancellationToken cancellationToken)
        => store.SaveAsync(key, payload, cancellationToken);
    public ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken)
        => store.DeleteAsync(key, cancellationToken);
    public ValueTask<IOwnedRecordBatch> BeginBatchAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult<IOwnedRecordBatch>(new OwnedBatch(store.StartTransaction(cancellationToken)));

    // Keep the zero-copy overload off transactions returned by the public store API.
    private sealed class OwnedBatch(SegmentCoreTransaction transaction) : IOwnedRecordBatch
    {
        public ValueTask SaveOwnedAsync(string key, byte[] payload, CancellationToken cancellationToken)
            => transaction.SaveOwnedAsync(key, payload, cancellationToken);
        public ValueTask SaveAsync(string key, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
            => transaction.SaveAsync(key, payload, cancellationToken);
        public ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken)
            => transaction.DeleteAsync(key, cancellationToken);
        public ValueTask CommitAsync(CancellationToken cancellationToken) => transaction.CommitAsync(cancellationToken);
        public ValueTask DisposeAsync() => transaction.DisposeAsync();
    }

    public ValueTask<SegmentCoreCheckpointResult> CheckpointAsync(CancellationToken cancellationToken)
        => store.CheckpointAsync(cancellationToken);
    public ValueTask<SegmentCoreIntegrityResult> VerifyIntegrityAsync(CancellationToken token)
        => store.VerifyIntegrityAsync(token);
    public ValueTask<SegmentCoreBackupResult> BackupAsync(string directory, SegmentCoreBackupOptions? options, CancellationToken token)
        => store.BackupAsync(directory, options, token);
    public ValueTask<SegmentCoreCompactionResult> CompactAsync(SegmentCoreCompactionOptions options, CancellationToken token)
        => store.CompactAsync(options, token);

    // SegmentCore validates the journal when the transaction is prepared.
    public int AdmitPut(int length, string key, int bytes) => length;

    public bool IsAdmissionRejection(Exception error) =>
        error is OperationCanceledException or ObjectLog.ObjectLogBackpressureException;

    public ValueTask<CompactionEstimate> GetCompactionEstimateAsync(SegmentCoreCompactionOptions options, CancellationToken token)
        => store.GetCompactionEstimateAsync(options, token);

    public ValueTask<SearchIndexStorageIdentity> GetSearchIndexStorageIdentityAsync(CancellationToken token)
    {
        var identity = store.GetSearchIndexStorageIdentity(token);
        return ValueTask.FromResult(new SearchIndexStorageIdentity(identity.EntryCount, identity.Fingerprint));
    }

    public ValueTask<int> CountAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(store.Count);
    }

    public ValueTask<IReadOnlyList<string>> GetKeysSnapshotAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(store.GetKeysSnapshot());
    }

    public ValueTask<KeyInventory> GetKeyInventoryAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var keys = store.GetKeysSnapshot(out var maximumFrameBytes);
        return ValueTask.FromResult(new KeyInventory(keys, maximumFrameBytes));
    }
}

// This session owns the directory for its lifetime. Checkpoints can rebase the
// index, but only an embedded maintenance session can retire physical segments.
internal sealed class SegmentCoreJournalSession(SegmentCoreStore store, ISegmentWindowReader? windowReader)
    : IWindowedJournalSession, IVerifiedJournalReader
{
    public StorageCommitInfo CommitInfo => store.CommitInfo;
    public JournalWriteLimits? WriteLimits => new(int.MaxValue, TransactionWriteAheadLog.MaximumMutations,
        ObjectLog.ObjectLogFormat.MaximumFrameBytes, 1024 * 1024);

    public IJournalReadSnapshot<SegmentCoreRecord> OpenReadSnapshot() => store.OpenJournalSnapshot(windowReader);
    public ValueTask DisposeAsync() => store.DisposeAsync();
    public ValueTask<SegmentCoreCheckpointResult> CheckpointAsync(CancellationToken cancellationToken)
        => store.CheckpointAsync(cancellationToken);
    public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
        => store.GetAsync(key, cancellationToken);
    ValueTask<byte[]?> IVerifiedJournalReader.ReadVerifiedAsync(string key, byte[] candidate, CancellationToken token)
        => store.ReadVerifiedAsync(key, candidate, token);
    public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken)
        => store.ContainsKeyAsync(key, cancellationToken);
    public ValueTask<IReadOnlyList<SegmentCoreRecord>> ReadManyAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
        => store.ReadManyAsync(keys, cancellationToken, windowReader);
    public (string Key, byte[] Payload) Unpack(SegmentCoreRecord record) => (record.Key, record.Payload);
    public bool FitsReadWindow(ReadOnlySpan<string> keys, int byteBudget, CancellationToken token)
        => store.FitsReadWindow(keys, byteBudget, token);

    // Expose the journal capability only here. Public transactions and provider
    // batches keep their respective copying and ownership boundaries.
    private sealed class JournalBatch(SegmentCoreTransaction transaction) : IImmutableJournalBatch
    {
        public ValueTask SaveJournalAsync(string key, byte[] snapshot, CancellationToken token)
            => transaction.StageSnapshotAsync(key, snapshot, token);
        public ValueTask SaveAsync(string key, ReadOnlyMemory<byte> payload, CancellationToken token)
            => transaction.SaveAsync(key, payload, token);
        public ValueTask<bool> DeleteAsync(string key, CancellationToken token) => transaction.DeleteAsync(key, token);
        public ValueTask CommitAsync(CancellationToken token) => transaction.CommitAsync(token);
        public ValueTask DisposeAsync() => transaction.DisposeAsync();
    }

    public int Count => store.Count;
    public IReadOnlyList<string> GetKeysSnapshot() => store.GetKeysSnapshot();
    ValueTask<IAtomicRecordBatch> IAtomicBatchSource<IAtomicRecordBatch>.BeginBatchAsync(CancellationToken token)
        => ValueTask.FromResult<IAtomicRecordBatch>(new JournalBatch(store.StartTransaction(token)));
}
