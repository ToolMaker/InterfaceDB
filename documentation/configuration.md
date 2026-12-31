# Configuration Guide

## Contract Configuration

Every repository receives an `IDbContractConfigDto<TContract>`. From preview.21, `AddMemoryRepository<T>("cart")` can build this configuration from the stored interface.

| Member | Purpose |
|---|---|
| `EnvelopeDICacheKey` | Default DI/database registration key. |
| `ContractName` | Logical contract/storage name. |
| `FileExtension` | Payload extension, normally `.mpk`. |
| `DataRoot` | Root directory containing active-version folders. A Memory repository has no directory. |
| `ActiveVersion` | Current persisted contract version such as `1.0.0`. |
| `RepositoryType` | Select FileSystem, SegmentCore, AtlasCore or [Memory](memory-repository.md) for local storage. Memory is available from preview.21. |
| `ObjectCardinality` | Whether a logical identity has one or multiple physical objects. |
| `StoragePolicy` | Default runtime tuning for the repository. |
| `ContractPath` | Contract-baseline source location used by maintenance tooling. |
| `ImplementationsPath` | Concrete implementation source location used by tooling. |
| `MigrationsPath` | Migration source location used by tooling. |

## Index settings by responsibility

| Choice | Where to set it |
| --- | --- |
| What to search | `[SearchIndex]` on contract types or members. Combine modes per member. No parallel index list is needed. |
| How to look up and hold values | Register `IPropertyIndexFactory` and `IIndexRepositoryFactory` globally or by `EnvelopeDICacheKey`. |
| Whether to save embedded restart data | `StoragePolicy.UsePersistentSearchIndexCatalog` and `SearchIndexWriteBehindInterval` on eligible SegmentCore or Atlas registrations. |
| Whether the host can filter | `WithServerSearch` per alias. `TcpSearchOptions` sets bounds, factories, retention and optional `LocalIndex`. |
| Whether the client sends supported filters | `TcpRepositoryOptions<TContract>.UseServerSearch` defaults to true. The host still needs its own registration. |

Use the [index selection guide](indexes.md) for defaults and examples. [Local checkpoints](local-search-indexes.md) affect startup. Data access, record durability and cache placement have their own settings.

### Relationships

For [joins and existence filters](relationships.md), configure each local repository as usual.
With one local store on each side, put `[StorageRelationship(typeof(ICustomer), nameof(ICustomer.Id))]`
on the source interface's `CustomerId` property. The relationship is registered automatically
under `CustomerId`. For an embedded `ICustomer`, use `[StorageRelationship(nameof(ICustomer.Id))]`.
Use `Name` for a stable DI key or to distinguish properties with the same name.
Use `AddRelationship` to select specific registrations, override the mapping or set read limits.
Put authorization in a scoped relationship policy. Both styles have been available since preview.19.

<a id="authentication-and-data-policies--preview14"></a>

## Authentication and data policies

Local embedded repositories still require no token. For remote access, configure transport
authentication separately from store/operation permission and tenant/group selection.
`IDataAccessPolicy` belongs to each server registration, not the client storage configuration.
The same interface may have several keyed registrations with different policies.

Use `[StorageAccessClaim("tenant_id")]` on a readable string ownership property and
`AddContractDataAccessPolicy` at the server composition root to enforce it. The attribute adds
an exact query index. Enable the matching server policy to enforce authorization.
Register the configured `IObjectSerializer<T>` under the selected DI key. A client can
select an authorized membership. The server decides whether to accept that selection.

**Partition and property indexes serve different purposes.** `AddPartitionKeyIndex` catalogs
keys within each authorized partition. Choose disabled, lazy or eager creation with budgets
for keys, partitions and estimated bytes. The sample host reads these from `partitionIndex`.
[Property indexes](indexes.md) narrow a query inside the authorized dataset. Neither kind
grants access. Configure typed ownership validation through DI. See [policy configuration
and migration](data-access-policies.md) and [JWT configuration](jwt-authentication.md).

For [native database accounts](native-account-authentication.md), select `Provider` mode
and configure `localAccounts` on the sample host. Choose the account count policy,
credential encryption and account creation permissions separately from data access.
[Login per TLS connection](native-account-authentication.md#optional-login-per-tls-connection)
requires both client and host settings. Use matching preview.24 packages and coordinate the
[protected record upgrade](preview24-release-notes.md#tcp-compatibility).

## Stored Runtime Types

Every repository uses a frozen `StoredRuntimeTypeAllowlist<TContract>` before constructing a
persisted concrete type. The compatibility default enrolls closed concrete implementations already
declared in the contract assembly. It does not expand when an unrelated assembly is loaded later.

Pass an explicit allowlist when implementations live in another assembly or when production should
admit a narrower set:

```csharp
using Idb.Libraries.Abstractions.Services.Serialization;

var personTypes = new StoredRuntimeTypeAllowlist<IPerson>(
    typeof(Student),
    typeof(Employee));

services.AddRepository(
    personOptions,
    runtimeTypeAllowlist: personTypes);

// SegmentCore accepts the same named argument:
services.AddSegmentCoreRepository(
    segmentCorePersonOptions,
    runtimeTypeAllowlist: personTypes);
```

Include every concrete type already present in a live store before upgrading. Reads reject an
unenrolled persisted identifier before object construction, and writes reject an unenrolled runtime
type. The default does not enable legacy non-`IDB` typeless payloads.

## Storage Policy

Create policies from the immutable default record:

```csharp
var policy = StoragePolicy.ForHardwareProfile(StorageHardwareProfile.Portable) with
{
    DurabilityMode = StorageDurabilityMode.Durable,
    ObjectCacheMode = StorageObjectCacheMode.MetadataOnly,
    MaxConcurrency = 8,
    WatchStorageChanges = true
};

services.AddRepository<IPerson>(personOptions, storagePolicy: policy);
```

`StoragePolicy` is the provider-neutral layer. It carries the hardware profile, repository
concurrency, read concurrency, batching, caching, notification, and coordination intent.
Use `ForHardwareProfile` rather than changing only the `HardwareProfile` property: the factory
also seeds the matching concurrency, batching, buffer, and hydration values.

| Hardware profile | Provider-neutral starting point | SegmentCore starting point |
|---|---|---|
| `Portable` | 12 write workers, 12 read workers, 4,096-object bulk window | 8 stripes/read groups, explicit flush, 1,024-write queues, 64 MiB segments |
| `LowMemory` | At most 2 workers, 256-object window, no eager hydration | 2 stripes, 256-write queues, 16 MiB segments, small read/compaction windows |
| `HighThroughput` | CPU-scaled bounded concurrency, 8,192-object window, 64 KiB file buffers | 8 stripes, larger queues/write coalescing/read windows, explicit flush |
| `WindowsNvme` | CPU-scaled bounded concurrency and larger buffers | Qualified 8-stripe Windows write-through profile used by the maintained NVMe benchmarks |
| `Custom` | Application-owned values | Requires explicit `SegmentCoreRepositoryOptions` |

Profiles are reproducible starting points, not hardware detection. In particular,
`WindowsNvme` must be selected deliberately after validating the actual filesystem, controller,
power-loss behavior, and tail latency.

The append-only provider has its own registration path and maintenance options:

```csharp
using Idb.Storage.SegmentCore;

services.AddSegmentCoreRepository<IPerson>(
    segmentCorePersonOptions,
    SegmentCoreRepositoryOptions.ForHardwareProfile(StorageHardwareProfile.HighThroughput) with
    {
        MinimumMutationsPerCheckpoint = 10_000
    });
```

See [SegmentCore Storage Provider](segment-core-storage-provider.md) before changing durability or compaction defaults.

The registration argument overrides `personOptions.StoragePolicy`.

For SegmentCore, configuration precedence is deterministic:

1. The `StoragePolicy` registration argument overrides the policy on the contract configuration.
2. When provider options are omitted, the effective policy's hardware profile creates a complete
   `SegmentCoreRepositoryOptions` instance; `MaxReadConcurrency` flows into physical read parallelism.
3. Explicit `SegmentCoreRepositoryOptions` win completely. Seed them with
   `ForHardwareProfile(...)` and use record `with` expressions for selective overrides.

The resolved policy and options are registered in dependency injection and are also available from
`ISegmentCoreRepositoryMaintenance<TContract>.StoragePolicy` and `.Options`. This makes the actual
repository, stripe, queue, read, transaction, checkpoint, and compaction settings observable at runtime.

The complete SegmentCore option graph also exposes `HashAlgorithm`, `HashSeed`, `GroupCommitDelay`,
`MaximumBatchRecords`, `MaximumCombinedWriteBytes`, `WalRecycleMinimumReclaimBytes`,
`WalMaximumBytesBeforeForcedRecycle`, `StreamingBatchRecords`, and
`SynchronousPointReadMaximumBytes`. Keep the WAL maximum greater than or equal to its minimum
reclaim threshold. A zero point-read threshold forces asynchronous point reads; the portable
64 KiB default uses a dedicated synchronous random-access handle only for small local frames.
These are physical provider settings, so prefer a named profile and change one variable at a time
under the maintained scale and transaction gates.

### Core Choices

| Setting | Default | Guidance |
|---|---:|---|
| `DurabilityMode` | `Performance` | Use `Durable` for proposal recovery and cross-process ordering. |
| `ObjectCacheMode` | `MetadataOnly` | Use `StrongObject` for a bounded hot dataset; `WeakObject` when the application should control lifetime. |
| `ScalarSnapshotBudgetBytes` | `0` | Optional [private copies for repeated local reads](#repeated-local-reads). Requires explicit `StrongObject` caching. |
| `MaxConcurrency` | 12 | Tune against storage latency and payload size; more workers can make one device slower. |
| `MaxReadConcurrency` | 12 | Bounds provider read groups; SegmentCore also caps this at its selected profile's physical-read limit. |
| `ReadExecutionPolicy` | `null` | Optional application service for [choosing CPU workers within a read](read-execution-policy.md). Configure in code. The default retains the provider's bounded scheduling. |
| `BulkWriteBatchSize` | 4,096 | Lower it to reduce peak task/result memory. |
| `UseSingleWriteBuffer` | `false` | Often improves small/medium object writes at the cost of one payload byte array. |
| `HydrateOnInitialize` | `true` | Disable for faster write-heavy startup or metadata-only stores. |
| `RaiseNotifications` | `true` | Disable only if in-process lifecycle subscribers are not needed. |
| `WatchStorageChanges` | `true` | Disable when no external process edits the data root. |
| `MaximumStoredObjectBytes` | 256 MiB | File-backed readers reject larger envelopes before allocating the complete payload; use a lower positive limit when legitimate objects are smaller. |

### Repeated local reads

When a File, SegmentCore, Atlas, Titan or Orion repository repeatedly returns the same records,
it can reuse the decoded values of a committed revision. Start with the existing
`policy` for that local registration to retain its profile and durability settings.
Set the budget in code. The setting is excluded from JSON.

```csharp
var reads = policy with
{
    ObjectCacheMode = StorageObjectCacheMode.StrongObject,
    ScalarSnapshotBudgetBytes = 8 * 1024 * 1024
};

services.AddFileRepository<IPerson>(personOptions, storagePolicy: reads);
```

Each reader gets a separate editable object, envelope and extension metadata
buffer. Immutable strings can share storage. A successful edit supplies a fresh
snapshot. An unsaved edit cannot alter a subsequent read or search. An eviction
only causes a later read to decode the committed bytes again.

On a storage read, the repository can seed this private copy from the row it
already decoded to build the index. It checks that the envelope owns that row
and copies it before returning anything to the caller. Pending writes have
to pass the normal validation and commit steps before readers can use them.
Size the budget for the working set. Repeatedly scanning a larger set can
evict copies before their next use and make the scan slower.

Use this for simple, deterministic records. A hit can skip the constructor and
decoder. Keep the default when either does work that must run on every read.
The built-in MessagePack serializer supports sealed implementations with only
scalar auto-properties and a conventional envelope property. Nested mutable
values, custom formatters, serialization callbacks, encrypted data, rotation
and custom lifecycles keep normal decoding. Other serializers need both
`IScalarSnapshotPolicy` and safe parallel decoding. The current Protobuf
serializer keeps normal decoding. A `[StorageCached]` attribute alone cannot
enable the optimization. Memory repositories have a [separate option](memory-repository.md#speed-up-repeated-reads-of-simple-objects).

Each registration has its own budget. Zero disables reuse. If another thread
is admitting a template, a reader can return its decoded value and skip that
cache fill. A later read can try again. The cache charges
`max(512, 256 + 2 × encoded record bytes)` per template, skips any template that
cannot fit, and evicts the oldest admitted templates first. For example, a
1,024-byte encoded record costs 2,304 budget bytes. This estimate allows for
string expansion and an envelope. Actual heap use varies with the model.
The budget covers only these templates. The existing strong cache, encoded
bytes and objects held by the application use additional memory. Compare
repeated reads, cold startup, writes and memory use before enabling this on a
large store. One-pass scans can evict frequently read records.

### Coordination Settings

`UseSidecarWriteLocks` protects the same payload across processes. Keep it enabled for Durable multi-process use. `WriteLockTimeout` and `WriteLockRetryDelay` control acquisition behavior. `StaleWriteLockTimeout` must exceed the longest legitimate write; setting it too low can misclassify a slow live writer after a process restart.

The defaults favor conservative cleanup with a five-minute stale threshold. Recovery-sensitive applications can lower it only after testing their maximum payload/write duration.

### Watcher Settings

`StorageChangeDebounce` coalesces repeated filesystem events. File change delivery is currently
at-least-once, so a local repository notification can also arrive as a watcher echo.
The watcher cannot safely suppress a change using a path alone. Another writer
can commit at that path before the event arrives. Handle duplicates and use a
rescan after a watcher error or overflow.

On Android, place `DataRoot` under the application's persistent internal files directory and set
`WatchStorageChanges = false` unless filesystem notifications have been qualified for the target
device. Do not place an authoritative InterfaceDB root in Android's cache directory. See
[SegmentCore Storage Provider](segment-core-storage-provider.md#android-support) for the Android
storage, trimming, AOT, and durability qualification boundary; the storage-location and watcher
guidance also applies to the file-per-object provider.

On iOS, place `DataRoot` in the application's persistent private container. InterfaceDB does not
start a `FileSystemWatcher` on iOS even when `WatchStorageChanges` is `true`, because .NET marks the
API unsupported there. Explicit rescans remain available. macOS and Mac Catalyst can use the
watcher, but applications that do not expect another process to edit the root can disable it.
Apple applications must also coordinate repository lifetime with application suspension; see
[SegmentCore Storage Provider](segment-core-storage-provider.md#apple-platform-support).

### Provider Applicability

The shared policy deliberately does not contain provider-format details. File buffering, sidecar
locks, and filesystem watchers apply to the file-per-object provider. SegmentCore's stripe, hash,
queue, segment, transaction, checkpoint, read, and compaction settings live in
`SegmentCoreRepositoryOptions`. Durable format identity cannot change after creation without
migration. The hardware profile connects the layers without making the core InterfaceDB package
depend on a particular storage engine.

File, SegmentCore and Atlas keep their live property indexes in memory. Each local database
key and contract has a singleton index manager within its DI container. Updates and deletes
maintain that database's indexes.

Plaintext SegmentCore and Atlas repositories can also save a derived catalog for faster
startup. It has no separate durability setting. InterfaceDB checks the catalog checksum,
contract and runtime-type schemas, entry count and storage identity before loading the
values into memory. If validation fails, it rebuilds the indexes from authoritative
envelopes and republishes the catalog. With repository encryption or record protection,
the provider disables catalog persistence and purges stale catalogs on startup.

Set `StoragePolicy.UsePersistentSearchIndexCatalog = false` to rebuild from records on
every open. With the default `true`, set `SearchIndexWriteBehindInterval` to coalesce
committed changes in the background. A null interval preserves the default rebuild
and shutdown behavior.

[Server-side TCP search](tcp-repository.md#server-side-search) keeps separate indexes
for the authorized data partitions of each alias. Set `TcpSearchOptions.LocalIndex`
on the host to store encrypted local checkpoints for eligible retained indexes.
See [local search index configuration](local-search-indexes.md) for both setups,
key management and recovery after restoring or copying a database.

## Multiple Databases For One Contract

```csharp
services.AddRepository<IPerson>(localOptions, "LocalPeople");
services.AddRepository<IPerson>(secureOptions, "SecurePeople");

var local = provider.GetInterfaceDbRepository<IPerson>("LocalPeople");
var secure = provider.GetInterfaceDbRepository<IPerson>("SecurePeople");
```

Use the same key when registering keyed encryption. An explicit named encryption registration replaces the repository's same-key fallback whether it is added before or after repository registration. The first repository registration also receives unkeyed compatibility aliases; applications with multiple stores should resolve explicitly by key.

## Conditional envelope writes

File writes now require `UseSidecarWriteLocks = true`, including Performance mode. Custom serializers require `IRevisionObjectSerializer<T>` and custom file coordinators require `IConditionalFileWriteCoordinator`. Register an optional keyed `IWriteConflictStrategy<T>` before resolving the repository; absent configuration selects strict timestamp equality. See [Envelope revisions](envelope-revisions.md) for contracts and upgrade requirements.
