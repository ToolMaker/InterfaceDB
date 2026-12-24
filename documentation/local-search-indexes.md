# Save search indexes locally

Use memory for lookups and let each database host save a local copy of its index in the background. A copy makes the next startup cheaper when enough records are unchanged. **The repository that owns the records decides whether the copy is current.** A missing index costs a rebuild. A missing database still prevents a TCP query.

For example, a regional host with an index of 10,000 orders can reload its search keys after a restart, check what changed and read the matching orders. It does not have to download the orders to a phone or ask a remote cache for each key. If the application uses a local-first or remote-first repository, keep that choice for record synchronization. It is independent of index storage.

| Where the query runs | Live data structure | Optional restart data |
| --- | --- | --- |
| Embedded SegmentCore or Atlas | One index manager per database key and contract | Each eligible database's existing local catalog |
| TCP host | Retained in-memory indexes per alias and authorized data partition | An encrypted checkpoint in a dedicated local SegmentCore store, or an injected `ITcpSearchIndexStore` |
| File, Memory, temporary projected views | In-memory indexes | No separate persistent catalog from these options |

The saved copy contains keys, indexed values and validation metadata. The host rebuilds the in-memory lookup structures from these values. Recovery still needs CPU and memory. The database's primary key index, record durability, write acknowledgement, subscriptions and conflict checks stay independent of this feature.

## Embedded SegmentCore and Atlas

Start from the policy already used for the contract. Here `configuration` is the application's existing contract configuration.

```csharp
using Idb.Libraries.Abstractions.Options;
using Idb.Storage.SegmentCore;
using Microsoft.Extensions.DependencyInjection;

var policy = (configuration.StoragePolicy ?? StoragePolicy.Default) with
{
    UsePersistentSearchIndexCatalog = true,
    SearchIndexWriteBehindInterval = TimeSpan.FromSeconds(30)
};
services.AddSegmentCoreRepository(configuration, storagePolicy: policy);
```

For an Atlas contract use `services.AddAtlasCoreRepository(configuration, storagePolicy: policy)` from `Idb.Storage.AtlasCore`. Register the appropriate provider once per database. Keep the existing encryption and other registration arguments.

| Settings | Behavior |
| --- | --- |
| `UsePersistentSearchIndexCatalog = false` | Rebuild from records on initialization. Leave the background writer disabled. |
| `true` and a null interval, the defaults | Restore a valid catalog. Checkpoint on a rebuild and on clean shutdown when dirty. |
| `true` and an interval from 1 ms to 1 day | Coalesce committed changes. Try a background checkpoint after the interval and drain remaining work at shutdown. |

A checkpoint exports the current index, so choose a longer interval for a large, frequently edited store. The delay starts with a change. Idle stores do no periodic work. The background writer uses the internal commit boundary even when public notifications are disabled. A concurrent commit can postpone publication. A failed write leaves the catalog dirty for a later change or shutdown. An incomplete or stale copy does not replace the authoritative data.

Eligible catalogs live below the provider's version directory in `search-indexes/*.idbsidx`. They contain **plaintext indexed values**. Protect the directory like the source database. The checksum detects damage. It does not authenticate the file against a malicious local writer. Disable catalogs on an untrusted volume. Existing repository encryption and record protection rules keep protected stores memory-only and purge stale plaintext catalogs. Setting an interval cannot override those rules.

On initialization the provider checks schema fingerprints, the catalog checksum, entry counts and storage identity. Any mismatch causes a rebuild. An ordinary close can do one final write, so await disposal of the owning service provider.

## TCP host

Enable this at the server composition root, after choosing the [server-side search contract](tcp-repository.md#server-side-search). Client code and the wire protocol stay the same. The example uses your existing authorized `hostOptions`, store, manifest, contract, stable serializer and a dedicated persistent `IKeyProvider` supplied by the host.

```csharp
using Idb.Transport;

await using var indexes = await SegmentCoreSearchIndexStore.OpenAsync(
    localCacheRoot, maximumPartitions: 32);

var search = new TcpSearchOptions
{
    MaximumCachedPartitions = 4,
    LocalIndex = new TcpSearchIndexPersistence
    {
        Store = indexes,
        KeyProvider = indexKeyProvider,
        DatasetVersion = "orders-production-v1",
        WriteBehindInterval = TimeSpan.FromSeconds(30)
    }
};

var orders = new TcpStoreRegistration("orders", manifest, store)
    .WithServerSearch(contract, serializer, search);

await using var host = await TcpStoreHost.StartAsync(
    hostOptions with { Stores = [orders] });
// Run the application here. Dispose the host before the index store.
```

For an existing stable projected record endpoint, use the following registration in place of `orders` above. Keep the approved field list and write policy.

```csharp
var orders = new TcpStoreRegistration("orders", manifest, store)
    .WithRecordAccess(contract, serializer, fields, writePolicy)
    .WithServerSearch(search with { ReuseStableProjectedIndexes = true });
```

### Configure the sample host from JSON

For the [typed profile sample](../samples/InterfaceDB.TcpRepository.Client/README.md),
leave `profileRecordAccess` and `profileServerSearch` enabled with subject isolation.
Add this optional section to the host's existing JSON. The example settings file
leaves it out, so its default is unchanged.

```json
{
  "localIndex": {
    "directory": "./profile-indexes",
    "datasetVersion": "profiles-production-v1",
    "encryptionKeyEnvironmentVariable": "IDB_PROFILE_INDEX_KEY",
    "writeBehindInterval": "00:00:30",
    "maximumCachedPartitions": 4,
    "maximumStoredPartitions": 32
  }
}
```

Use a dedicated Base64-encoded 32-byte random key supplied by your host's secret
manager through the named environment variable. Reuse that key across restarts.
Keep the key value out of JSON and source control. The relative directory resolves
against the hostsettings file. Give the service an exclusive, private directory
outside both the database and credential trees. Avoid links or aliases to those trees.
The sample rejects invalid settings, a missing key or reuse of its account storage key.
Remove the section to disable local index persistence. For a different contract, use
the host API above.

### When TCP can reuse an index

- Enable only for a reliable, complete change feed and a stable view. Every authorized reader in one data partition must see identical searchable values for the same record revision. Keep temporary views for projections that depend on the caller, time or other untracked state. Existing restrictions on encrypted, rotating and caller-dependent data still apply.
- Choose a unique `DatasetVersion` for this database and view. Keep it stable through ordinary restarts. **Change it when restoring or forking the database, changing how values are projected, or making changes outside the tracked writer.** Two copies of a database can otherwise have matching change cursors and different data.
- Use a separate, persistent encryption key for checkpoints. The built-in protection authenticates the alias, database generation, manifests, approved scope, index schema and negotiated limits. Key rotation can read a previous key and republish under the current key. Losing a checkpoint key causes a rebuild. Do not use a user's token or password for this purpose.
- Each search requires the usual authorized lease. After loading an index the host verifies the change cursor, applies tracked changes and checks the committed revision clock. Missing history, a reset or too many changes triggers an authorized rebuild. A real clock or storage error still fails the request. Current records and any identity proofs come from the current lease.
- There is no automatic preloading of all tenants. A search builds or refreshes the active partition and schedules a checkpoint if needed. A write without a subsequent search can leave the checkpoint behind. The next search checks the feed before returning matches. Dirty idle indexes can be evicted before the interval. An older usable checkpoint or a fresh rebuild covers that case.

### Capacity and operations

| Setting | Default | Scope |
| --- | --- | --- |
| `TcpSearchOptions.LocalIndex` | `null` | No disk checkpoints until explicitly configured |
| `MaximumCachedPartitions` | 4 | Idle indexes in memory per alias. Must be positive with local checkpoints. |
| `maximumPartitions` | 32 | Live checkpoint keys shared by all aliases using this store. Old entries can be evicted. |
| `MaximumCheckpointBytes` | 16 MiB | Encoded bytes per partition before encryption, configurable from 1 KiB through 48 MiB |
| `WriteBehindInterval` | 30 seconds | Per alias, 1 ms through 1 day |
| `maintenanceIntervalBytes` | 64 MiB | SegmentCore maintenance check after this much checkpoint traffic, 1 MiB through 1 GiB |

Open one store per local directory. It owns the `idb-search-checkpoints-v1` child under `localCacheRoot`. Keep this private and separate from record storage. Inject the same instance into any aliases sharing its capacity. SegmentCore fits a serialized background writer. Its mutation log allows online compaction. A first write after reopen checks for obsolete data too. Capacity limits bound live entries, not disk use during compaction, WAL retention or memory used to stage snapshots. Leave working space for both old and new data.

An explicit `OpenAsync` failure is visible to the host. To start without a damaged or unavailable index directory, configure `LocalIndex = null` or supply a new private directory and reopen. No record restore is needed for a lost checkpoint. After open, a failed checkpoint read falls back to rebuilding. A failed or oversized write leaves the live index usable. The optional `OnCheckpoint` callback receives only `Miss`, `Restored`, `Discarded`, `Saved`, `ReadFailed` or `WriteFailed`. Keep observers quick and nonblocking.

Custom providers implement [ITcpSearchIndexStore](../InterfaceDB.Transport/Search/ITcpSearchIndexStore.cs) and store opaque encrypted bytes under opaque keys. They must support concurrent readers and writers, atomic value replacement and bounded I/O. A host borrows the store. Allow pending writes to finish before disposing it. Each writer coalesces signals and performs encryption and I/O outside the index lock.

## Measure on your workload

The [restart benchmark](../StorageBenchmarks.Memory/README.md#measure-index-recovery) times host startup, password login, the first exact query and repeat searches separately. Start with a small dataset. A small store can rebuild faster than opening another storage engine. Check enumeration pages and result equality alongside latency. Timing a warm lookup alone will miss the startup cost.
