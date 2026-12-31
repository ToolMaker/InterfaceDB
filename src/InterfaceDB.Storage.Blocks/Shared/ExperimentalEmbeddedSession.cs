using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Transactions;

namespace InterfaceDB.Repositories.Adapters.Embedded;

// The typed repository composes the shared envelope engine with a record session.
internal sealed class ExperimentalEmbeddedSession<TRecord>(IRecordSession<TRecord> store) : IEmbeddedStorageSession<TRecord>, IRecordPayloadComparer
{
    public RetainedVersionStatistics RetentionStatistics => new(0, 0, 0, 0, 0, 0, 0);
    public ValueTask<IRetainedPayloadLease> AcquireRetainedAsync(string key, CancellationToken token)
        => throw new NotSupportedException("Historical edit leases are not implemented by this experimental provider.");
    public ValueTask<SearchIndexStorageIdentity> GetSearchIndexStorageIdentityAsync(CancellationToken token)
        => throw new NotSupportedException("Persistent search catalogs are not implemented by this experimental provider.");
    public bool IsAdmissionRejection(Exception error) => error is OperationCanceledException or StorageAdmissionException;
    public int AdmitPut(int length, string key, int bytes) => checked(length + 8 + System.Text.Encoding.UTF8.GetByteCount(key) + bytes);
    public void ThrowIfUnavailable() => store.ThrowIfUnavailable();
    public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default) => store.GetAsync(key, cancellationToken);
    public ValueTask<bool> MatchesPayloadAsync(string key, byte[] candidate, CancellationToken token)
        => RecordPayloadComparison.MatchesAsync(store, key, candidate, token);
    public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken = default) => store.ContainsKeyAsync(key, cancellationToken);
    public ValueTask<IReadOnlyList<TRecord>> ReadManyAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken = default)
        => store.ReadManyAsync(keys, cancellationToken);
    public ValueTask<int> CountAsync(CancellationToken cancellationToken = default) => store.CountAsync(cancellationToken);
    public ValueTask<IReadOnlyList<string>> GetKeysSnapshotAsync(CancellationToken cancellationToken = default) => store.GetKeysSnapshotAsync(cancellationToken);
    public ValueTask<KeyInventory> GetKeyInventoryAsync(CancellationToken cancellationToken = default) => store.GetKeyInventoryAsync(cancellationToken);
    public IAsyncEnumerable<TRecord> StreamAllAsync(CancellationToken cancellationToken = default) => store.StreamAllAsync(cancellationToken);
    public IAsyncEnumerable<IReadOnlyList<TRecord>> StreamBatchesAsync(CancellationToken cancellationToken,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyList<TRecord>>>? readWindow = null)
        => store.StreamBatchesAsync(cancellationToken, readWindow);
    public ValueTask SaveOwnedAsync(string key, byte[] payload, CancellationToken cancellationToken = default) => store.SaveOwnedAsync(key, payload, cancellationToken);
    public ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => store.DeleteAsync(key, cancellationToken);
    public ValueTask<IOwnedRecordBatch> BeginBatchAsync(CancellationToken cancellationToken = default) => store.BeginBatchAsync(cancellationToken);
    public ValueTask DisposeAsync() => store.DisposeAsync();
}
