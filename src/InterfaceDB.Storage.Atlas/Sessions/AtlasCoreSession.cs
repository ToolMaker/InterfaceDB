// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Maintenance;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage.Atlas.Internal;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Transactions;

namespace InterfaceDB.Engine.Storage.Atlas.Sessions;

internal interface IAtlasCoreSession : IEmbeddedStorageSession<AtlasCoreRecord>,
    IEmbeddedSessionState, IRetainedPayloadSource, ICheckpointStore<AtlasCoreCheckpointResult>
{
    AtlasCoreStatistics Statistics { get; }
    ValueTask<AtlasCoreIntegrityResult> VerifyIntegrityAsync(CancellationToken token);
    ValueTask<AtlasCoreBackupResult> BackupAsync(string directory, AtlasCoreBackupOptions? options, CancellationToken token);
    ValueTask<AtlasCoreCompactionResult> CompactAsync(AtlasCoreCompactionOptions options, CancellationToken token);
    void EnableRetainedVersions(RetainedVersionOptions options);
    ValueTask<CompactionEstimate> EstimateConcurrentCompactionAsync(AtlasConcurrentCompactionOptions? options, CancellationToken token);
    ValueTask<AtlasConcurrentCompactionResult> CompactConcurrentAsync(AtlasConcurrentCompactionOptions? options, CancellationToken token);
    IReadOnlyList<AtlasPartitionInfo> Partitions { get; }
    AtlasPartitionMaintenanceStatistics PartitionMaintenanceStatistics { get; }
    ValueTask FlushPartitionMaintenanceAsync(CancellationToken token);
    ValueTask<AtlasPartitionSplitResult> SplitBucketAsync(string key, CancellationToken token);
}

internal sealed class AtlasCoreSessionFactory(ISegmentWindowReader? windowReader = null) : IStorageSessionFactory<AtlasCoreOptions, IAtlasCoreSession>
{
    internal static AtlasCoreSessionFactory Instance { get; } = new();

    public async ValueTask<IAtlasCoreSession> OpenAsync(string directory, AtlasCoreOptions options, CancellationToken cancellationToken = default)
        => new AtlasCoreSession(await AtlasCoreStore.OpenAsync(directory, options, cancellationToken).ConfigureAwait(false),
            options.MaximumTransactionLogRecordBytes, windowReader);
}

internal sealed class AtlasCoreSession(AtlasCoreStore store, int maximumTransactionBytes, ISegmentWindowReader? windowReader)
    : IAtlasCoreSession, IStorageCommitBarrier, IJournalRecordSession<AtlasCoreRecord, AtlasCoreCheckpointResult>, IRecordPayloadComparer
{
    public ValueTask<bool> MatchesPayloadAsync(string key, byte[] candidate, CancellationToken token)
        => store.MatchesPayloadAsync(key, candidate, token);
    public ValueTask<IJournalReadIndex<AtlasCoreRecord>> OpenJournalIndexAsync(CancellationToken token)
        => store.OpenJournalIndexAsync(windowReader, token);
    public (string Key, byte[] Payload) Unpack(AtlasCoreRecord record) => (record.Key, record.Payload);
    public bool IsCapacityRejection(Exception error, bool staging) =>
        error is AtlasRouteRejectedException || (staging && error is ArgumentOutOfRangeException);

    public StorageCommitInfo CommitInfo => store.CommitInfo;
    public ValueTask FlushCommitsAsync(CancellationToken cancellationToken = default)
        => store.FlushCommitsAsync(cancellationToken);
    public AtlasCoreStatistics Statistics => store.Statistics;
    public RetainedVersionStatistics RetentionStatistics => store.RetentionStatistics;
    public ValueTask<IRetainedPayloadLease> AcquireRetainedAsync(string key, CancellationToken token)
        => store.AcquireRetainedAsync(key, token);
    public void ThrowIfUnavailable() => store.ThrowIfUnavailable();
    public ValueTask DisposeAsync() => store.DisposeAsync();

    public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
        => store.GetAsync(key, cancellationToken);
    public ValueTask<byte[]?> ReadVerifiedAsync(string key, byte[] candidate, CancellationToken token)
        => store.ReadVerifiedAsync(key, candidate, token);
    public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken)
        => store.ContainsKeyAsync(key, cancellationToken);
    public ValueTask<IReadOnlyList<AtlasCoreRecord>> ReadManyAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
        => store.ReadManyAsync(keys, cancellationToken, windowReader);
    public IAsyncEnumerable<AtlasCoreRecord> StreamAllAsync(CancellationToken cancellationToken)
        => store.StreamAllAsync(cancellationToken);
    public IAsyncEnumerable<IReadOnlyList<AtlasCoreRecord>> StreamBatchesAsync(CancellationToken cancellationToken,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyList<AtlasCoreRecord>>>? readWindow)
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
    private sealed class OwnedBatch(AtlasCoreTransaction transaction) : IOwnedRecordBatch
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

    public ValueTask<AtlasCoreCheckpointResult> CheckpointAsync(CancellationToken cancellationToken)
        => store.CheckpointAsync(cancellationToken);
    public ValueTask<AtlasCoreIntegrityResult> VerifyIntegrityAsync(CancellationToken token)
        => store.VerifyIntegrityAsync(token);
    public ValueTask<AtlasCoreBackupResult> BackupAsync(string directory, AtlasCoreBackupOptions? options, CancellationToken token)
        => store.BackupAsync(directory, options, token);
    public ValueTask<AtlasCoreCompactionResult> CompactAsync(AtlasCoreCompactionOptions options, CancellationToken token)
        => store.CompactAsync(options, token);

    public bool IsAdmissionRejection(Exception error) =>
        error is OperationCanceledException or AtlasRouteRejectedException;

    public void EnableRetainedVersions(RetainedVersionOptions options) => store.EnableRetainedVersions(options);

    public int AdmitPut(int length, string key, int bytes)
    {
        var total = checked(length + AtlasTransactionLog.CalculateTransactionEntryLength(AtlasGroupRecordKind.Put, key, bytes));
        AtlasTransactionLog.ValidateTransactionAdmission(total, maximumTransactionBytes);
        return total;
    }

    public ValueTask<CompactionEstimate> EstimateConcurrentCompactionAsync(AtlasConcurrentCompactionOptions? options, CancellationToken token)
        => store.EstimateConcurrentCompactionAsync(options, token);

    public ValueTask<AtlasConcurrentCompactionResult> CompactConcurrentAsync(AtlasConcurrentCompactionOptions? options, CancellationToken token)
        => store.CompactConcurrentAsync(options, token);

    public IReadOnlyList<AtlasPartitionInfo> Partitions => store.Partitions;
    public AtlasPartitionMaintenanceStatistics PartitionMaintenanceStatistics => store.PartitionMaintenanceStatistics;
    public ValueTask FlushPartitionMaintenanceAsync(CancellationToken token) => store.FlushPartitionMaintenanceAsync(token);
    public ValueTask<AtlasPartitionSplitResult> SplitBucketAsync(string key, CancellationToken token) => store.SplitBucketAsync(key, token);

    public async ValueTask<SearchIndexStorageIdentity> GetSearchIndexStorageIdentityAsync(CancellationToken token)
    {
        var identity = await store.GetSearchIndexStorageIdentityAsync(token).ConfigureAwait(false);
        return new SearchIndexStorageIdentity(identity.EntryCount, identity.Fingerprint);
    }

    public ValueTask<int> CountAsync(CancellationToken cancellationToken) => store.CountAsync(cancellationToken);

    public ValueTask<IReadOnlyList<string>> GetKeysSnapshotAsync(CancellationToken cancellationToken)
        => store.GetKeysSnapshotAsync(cancellationToken);

    public async ValueTask<KeyInventory> GetKeyInventoryAsync(CancellationToken cancellationToken)
    {
        var inventory = await store.GetKeyInventoryAsync(cancellationToken).ConfigureAwait(false);
        return new KeyInventory(inventory.Keys, inventory.MaximumFrameBytes);
    }
}
