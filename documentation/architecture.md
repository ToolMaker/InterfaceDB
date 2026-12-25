# InterfaceDB Architecture

InterfaceDB is an open-source interface database for .NET. A versioned C# interface defines the contract. Application services save, query and subscribe through repository abstractions. An envelope carries the metadata a provider needs to reconstruct the saved implementation.

InterfaceDB has three persistent local storage providers and an in-memory repository. File favors independently inspectable object files, file watching, and file-oriented migrations. SegmentCore favors dense append-only storage, atomic bulk transactions, checksummed WAL recovery, checkpointed primary locators, and bounded compaction. Atlas partitions storage by physical-key prefixes with independent writer groups. Memory holds committed snapshots in process and can use named backing repositories. All four use the repository and query/index abstractions.

All implemented modules are MIT licensed from preview.17. Optional composition modules
add local/remote repositories, peer relay synchronization, provider-to-provider startup
migration and three-way merge. Authentication and TCP remain optional for embedded users.
See the [package map](engine-modules.md#what-to-install), [managed setup architecture](server-managed-setups.md)
and [storage migration guide](storage-migration.md).

Object envelopes use the configured `IObjectSerializer<T>` through DI. TCP can reuse
that same registration; wire control framing is a separate concern. Higher-level
coordinators depend on capability interfaces rather than selecting concrete storage classes.

## Solution Layout

See [Core and storage modules](engine-modules.md) for the dependency graph, DI extension points and deployment notes.

- `Idb.Libraries` (the `InterfaceDB` package)
  C# contracts, attributes, repository API, managed policy and envelope handling, File and Memory adapters, and shared typed coordination for the two log stores.
- `src/InterfaceDB.Core.Abstractions` and `src/InterfaceDB.Core`
  Scalar index contracts, managed indexes, ordered read planning and revision coordination.
- `src/InterfaceDB.Storage.Abstractions`
  Independent capabilities for record sessions, files and resident data.
- `src/InterfaceDB.Storage.File` and `src/InterfaceDB.Storage.Memory`
  File I/O and publication, bounded segment reads, and in-process snapshot storage.
- `src/InterfaceDB.Storage.Atlas`
  Prefix-partitioned Atlas engine and provider integration.
- `InterfaceDB.Storage.SegmentCore`
  Packable append-only SegmentCore engine and InterfaceDB provider integration.
- `InterfaceDB.Storage.SegmentCore.Tests`
  Storage-engine recovery, transaction, maintenance, and end-to-end provider tests.
- `IdbDemoStorage`
  Demo contract/storage project for `Person`. This project is required by the solution and should be tracked as source.
- `InterfaceDb.ConsoleApp`
  Console smoke demo that writes and queries `IPerson` records.
- `InterfaceDb.IntegrationTests`
  Console integration harness used for process-level locking scenarios.
- `InterfaceDb.Tests`
  MSTest project discoverable by Visual Studio Test Explorer. It runs the integration harness.
- `MigrationTool`
  CLI for creating versioned contract baselines and migration stubs.
- `PerformanceCommon`
  Shared benchmark data factory.
- `StorageBenchmarks`
  BenchmarkDotNet comparison against InterfaceDB, SQL Server, Dapper, and EF Core.
- `StorageBenchmarks.Transactions`
  Transaction-oriented benchmark variant.

## Core Concept

Stored records are defined by interfaces. A contract interface must inherit `IStoredContract<TContract>` and be decorated with `[StorageScope]`.

Example:

```csharp
[StorageScope(VersionTag = "1.0.0")]
public interface IPerson : IStoredContract<IPerson>
{
    Guid Id { get; }
    string Name { get; }
    int Age { get; }
    string Role { get; }
}
```

Concrete storage objects implement the contract and expose an `Envelope` property with a non-public setter:

```csharp
public IObjectEnvelope<IPerson>? Envelope { get; private set; }
```

This is intentional. InterfaceDB treats these as storage-aware objects, not pure domain objects. The envelope is repository-owned metadata that lets a loaded object retain its storage reference.

## Envelope Model

`IObjectEnvelope<TContract>` exposes the [read-only identity](envelope-revisions.md#using-the-read-only-identity) of the record through `IEnvelopeIdentity`. The ID and revision refer to the same stored values. [Protected TCP](tcp-record-access.md#what-protects-a-save) signs that identity directly on the host. Clients receive only the approved view, its identity, proof and any negotiated synchronization receipt.

The storage envelope includes these fields.

- `EnvelopeCacheKey`
- `RevisionTimestampUtcMicroseconds`
- `VersionTag`
- `ObjectInstance`
- `Location`
- `State`

`Location` is an opaque provider locator. The file provider interprets it as a path; SegmentCore uses the physical envelope key. Future SQL, document, event-stream, or memory providers can assign their own locator semantics. `State` is provider-neutral and prevents a deleted in-memory storage object from being saved accidentally.

The envelope is the low-level DB metadata boundary. Upper layers usually receive the object itself, not a separate envelope wrapper, but the object keeps a reference to its envelope.

This supports fast file-backed behavior:

- loaded objects know their source file;
- repeat saves do not need to rediscover location;
- version information travels with the object;
- cache identity is preserved.

## Repository API

The main application entry point is `IRepository<TContract>`:

- `InitializeAsync`
- `SaveAsync`
- `QueryAsync`
- `ExistsAsync`

`InterfaceRepositoryDb<TContract>` validates that `TContract` is an interface and has `[StorageScope]`, then delegates work to `IIndexManager<TContract>`.

The active `IIndexManager<TContract>` is selected per registered contract:

- `PassthroughIndexManager<TContract>` is used when the contract has no searchable index metadata.
- `SearchIndexManager<TContract>` is used when `[SearchIndex]` metadata is discovered.

This keeps the no-index path small while allowing indexed contracts to maintain in-memory exact, range, prefix, suffix, and adaptive substring search structures.

The intended query routing boundary is:

- equality against the storage identity/logical envelope key goes directly to the envelope cache;
- range predicates belong to secondary indexes;
- the envelope cache must not become a range-query engine.

For `StorageObjectCardinality.Multiple`, one logical key can resolve to multiple physical envelopes. Equality lookup is therefore constant-time to the logical group plus the cost of returning the matching group members. Property ranges use the attribute-discovered per-field range index and return matching physical envelope keys.

## Dependency Injection

Repositories are registered with:

- `AddRepository<TContract>`
- `AddFileRepository<TContract>`
`ContractRepositoryType` currently exposes the file-system repository:

- `FileSystem`

The DI setup registers:

- serializer
- envelope repository
- index manager
- envelope lifecycle
- envelope cache
- reader/writer
- sidecar write lock
- file storage change watcher/handler
- optional migration strategy

## File Layout

Flat layout:

```text
Data/
  1.0.0/
    <key>.mpk
```

The active version comes from contract config, usually `IDbContractConfigDto<TContract>.ActiveVersion`. Sharded directory layouts were removed from the active implementation because they added migration and operational complexity before the storage model was stable.

## Serialization

`BinaryObjectSerializer<TContract>` uses MessagePack and writes the current `IDB6` plaintext envelope format. `IDB2`, `IDB3`, `IDB4`, and `IDB5` remain readable for backward compatibility.

Serialization is behind `IObjectSerializer<TContract>`. Default repository registration wraps `BinaryObjectSerializer<TContract>` with `EncryptingObjectSerializer<TContract>`, so the repository and providers retain one envelope boundary.

The current format stores:

- magic prefix: `IDB6`
- fixed-width little-endian revision timestamp in UTC microseconds
- version tag
- envelope cache key
- concrete runtime type name
- per-object cache flag
- encrypted field metadata
- optional opaque extension metadata
- serialized object payload

Envelope references are guarded during serialization to avoid object-envelope-object cycles. MessagePack uses `MessagePackSecurity.UntrustedData`. Before construction, a persisted runtime-type identifier must resolve through the frozen `StoredRuntimeTypeAllowlist<TContract>`; writes must also use an enrolled closed concrete implementation of the requested contract.

The compatibility default enrolls concrete implementations already declared in the contract assembly and never expands because another assembly is loaded later. Applications whose implementations live elsewhere, or that require a narrower production set, pass an explicit allowlist to `AddRepository`, `AddFileRepository`, or `AddSegmentCoreRepository`.

Legacy non-`IDB` typeless MessagePack payloads are disabled by default. The [offline maintenance tool](security-maintenance.md) uses explicit approved types, checks the inventory digest and verifies the converted destination before publication. `StoragePolicy.MaximumStoredObjectBytes` defaults to 256 MiB; file-backed reads reject a larger envelope before allocating its complete payload buffer.

`IDB3` added `IObjectEnvelope<TContract>.CacheObjectInstance`. `IDB4` added `EncryptedFields`. `IDB5` added optional opaque `ExtensionMetadata`, limited to 64 KiB. `IDB6` added the monotonic persisted revision used by conditional writes.

`IEnvelopeMetadataRepository<TContract>.SaveWithExtensionMetadataAsync` is the supported way to write extension metadata. It accepts a detached candidate and either a provider-issued exact cache key for an update or `null` for an insert. Staging remains internal, so callers cannot skip exact-key validation. Validation failures before staging leave the candidate detached; after staging begins, the candidate is consumed even when the provider write fails. Existing-key metadata writes require an explicit `EnvelopeWriteCondition`; the provider checks revision and metadata under the same write guard as the payload commit. See [Envelope revisions](envelope-revisions.md).

The preview.7 `IDB6` transition remains one-way for older readers: current readers accept `IDB2`–`IDB6`, while pre-preview.7 readers cannot read `IDB6`. Payloads still carry concrete .NET type names, so type and assembly renames remain a compatibility constraint.

## Encryption At Rest

Encryption is applied after complete-envelope serialization. Context-aware repository paths pass a derived storage context into the encryption layer:

```text
object -> IDB6 serialization -> contextual encryptor -> IDBE v3
IDBE v3 -> contextual decryptor -> IDB6 deserialization -> object
```

`EncryptionNone` is the default and leaves `IDB6` plaintext. `AesGcmEncryptor` writes authenticated `IDBE` version 3 frames containing the key identifier, random nonce, authentication tag, ciphertext, and a SHA-256 digest of the authenticated storage context. Associated data and the stored digest bind the payload to:

- provider identity (`file` or `segment-core`);
- contract assembly and full type name;
- repository registration key (`EnvelopeDICacheKey`);
- configured contract name;
- physical record key.

Moving a v3 frame to a different bound context fails authentication. An earlier authenticated frame still matches its original key. Local repositories can set `StoragePolicy.RollbackAnchor` to check the committed bytes against independent trusted state, including for a deletion or key rotation. Enroll existing data offline. The anchor does not hide filenames, directory names, sizes or timestamps.

`IDBE` version 1 and version 2 are contextless. Contextual repository reads reject them unless `AesGcmEncryptorOptions.AllowContextlessPayloadMigration` is enabled. Accepted legacy frames are marked for re-encryption. The File provider exposes `IEncryptionRotationOperation<TContract>.RotateAllAsync` for complete conversion. The offline converter can handle all three local providers. For an in-place upgrade, SegmentCore has no full-store rotation operation, so enumerate and materialize every record to trigger its bounded compare-before-replace path, then checkpoint and verify integrity. Reopen with the option disabled and enumerate every record again. Preview.8 and earlier cannot read v3, so rollback after v3 writes requires restoring the complete pre-upgrade backup.

An explicit named encryption registration replaces the repository's same-key fallback whether it is registered before or after the repository:

```csharp
services.AddRepository<IMyContract>(options, "Secure");
services.AddInterfaceDbAesGcmEncryption("Secure", keyProvider);
```

Custom repository encryption must implement `IContextualEncryptor`; a contextless `IEncryptor` fails closed when the repository requires contextual encryption.

## Field-Level Encryption

Field-level encryption is implemented through interface attributes and the envelope lifecycle.

```csharp
[StorageScope(VersionTag = "1.0.0")]
[EncryptedStorage("PeopleSecure")]
public interface IPerson : IStoredContract<IPerson>
{
    string Name { get; set; }

    [EncryptedStorageField("NationalId")]
    string NationalIdentifier { get; set; }
}
```

On write, `EnvelopeLifecycle<TContract>` asks `EncryptedStorageFieldProcessor<TContract>` to inspect the contract metadata, encrypt marked property values, store ciphertext in `Envelope.EncryptedFields`, and clear the concrete backing property before serialization.

On read, `EnvelopeLifecycle<TContract>` wraps the materialized object in `EncryptedStorageDispatchProxy<TContract>` when encrypted field definitions exist. Non-encrypted properties delegate to the concrete object. Encrypted getters decrypt the envelope field value on demand. Encrypted setters update the envelope ciphertext and clear the concrete backing property.

Saving a proxy uses its logical property values, preserving encrypted value types and explicit null
assignments. Concrete-implementation queries materialize an independent readable object; unsaved
changes remain private. Index discovery and cache attributes use the registered implementation's
metadata rather than the generated proxy type. Migration restores encrypted properties before the
first `Up` step, so later steps receive the preceding step's edits, including intentional nulls.
In preview.15, field encryption binds each value to its repository, final record key and declared
field name using the existing context-bound encryptor frame. The outer envelope format is unchanged.
Legacy field reads and reader-first rollout require the explicit options described in
[Field encryption upgrade](security.md#field-encryption-upgrade-preview15). Custom lifecycles must
receive a trusted repository context factory and implement the field-binding capability when
provider key allocation can change the initial key.

Field-only encryption protects only values selected with `[EncryptedStorageField]`. It does not encrypt `ExtensionMetadata` or other envelope fields. Use whole-envelope encryption when extension metadata is sensitive.

Encrypted values are excluded from search-index derivatives. Type-level `[SearchIndex]` discovery skips encrypted members, and applying `[SearchIndex]` directly to a member that also has `[EncryptedStorageField]` is rejected. SegmentCore disables and purges its plaintext persistent search-index catalog when repository encryption is active, then rebuilds indexes in memory from authoritative decrypted records.

The attribute argument is a profile label, not a secret. The repository's registered encryptor performs field encryption; the persisted label does not select a separate key resolver.

For a controlled plaintext-to-encrypted rollout, both `AllowUnencryptedPayloads` and `AllowContextlessPayloadMigration` are required by contextual repository reads. Use the same provider-specific complete conversion and verification process before disabling both settings.

`IKeyProvider` remains the simple single-key contract. `IRotatingKeyProvider` resolves an active key ID and historical keys by ID. New key-aware payloads store only the non-secret key ID; key material remains in the configured key store.

`WindowsCredentialEncryptionKeyStore` stores active and historical keys as Generic Credentials for the current Windows user:

```csharp
var keyStore = new WindowsCredentialEncryptionKeyStore("People");
keyStore.AddOrUpdateKey("key-2025", oldKey);
keyStore.AddOrUpdateKey("key-2026", currentKey);
keyStore.SetActiveKey("key-2026");

services.AddInterfaceDbWindowsCredentialEncryption(
    "People",
    new AesGcmEncryptorOptions
    {
        LegacyKeyId = "key-2025",
        RotationMode = EncryptionRotationMode.ReencryptOnRead
    });
services.AddRepository<IPerson>(options);
```

`LegacyKeyId` is required when a rotating provider must read version 1 `IDBE` files because those files predate key identifiers.

Rotation support differs by provider:

- `ReencryptOnRead` decrypts once with the payload's historical key and encrypts once with the active key. It does not process intermediate keys. File and SegmentCore replacements are committed only if the stored bytes have not changed since the read.
- The File provider registers `IEncryptionRotationOperation<TContract>.RotateAllAsync`. It acquires the exclusive File storage scope, drains pending writes, and rewrites every payload not already using the active key.
- SegmentCore does not register a full-store rotation operation. A complete SegmentCore rotation enumerates and materializes every record, checkpoints, verifies integrity, reopens in strict mode, and enumerates again.

Read-driven rotation is activated through `AesGcmEncryptorOptions.RotationMode` during encryption registration. It is intentionally not part of `StoragePolicy` because encryption behavior belongs to the selected encryption provider.

File-provider full rotation can be invoked in application code through `IEncryptionRotationOperation<TContract>` or from the maintenance CLI:

```text
dotnet run --project MigrationTool/MigrationTool.csproj -- encryption rotate
  --database People
  --data-root C:\Data\People
  --extension .mpk
  --legacy-key-id key-2025
```

The CLI project retains the `MigrationTool` name for backward compatibility, but presents itself as the InterfaceDB Maintenance Tool because it now owns baseline, migration-scaffolding, and File-provider encryption-maintenance commands.

Historical keys must remain available while any payload references them. For File stores, remove an old key only after full rotation and strict reopen verification. For SegmentCore, remove it only after complete enumeration, checkpoint, integrity verification, and a strict reopen/enumeration pass.

## Envelope Lifecycle

`EnvelopeLifecycle<TContract>` handles wrapping and unwrapping.

On write:

1. If the object has no envelope, a new envelope is resolved from DI.
2. If the object already has an envelope, that envelope is reused.
3. The object's envelope reference is temporarily cleared.
4. The envelope receives the object instance.
5. The file-name factory initializes key/location.
6. The writer serializes the envelope.
7. The object is unwrapped and receives the envelope reference again.

On read:

1. The file is deserialized into an envelope.
2. The envelope carries the object instance.
3. `Unwrap` sets the envelope reference back onto the object.
4. The caller receives the storage-aware object.

## File Name Factories

`FlatFileNameFactory<TContract>` creates:

```text
<DataRoot>/<Version>/<EnvelopeCacheKey>.<extension>
```

If the envelope already has a location, the factory leaves it alone.

## Storage Object Cardinality

`StorageObjectCardinality` controls how envelope-less objects receive physical identities:

- `Single`: the factory resolves one canonical key and path. Creating another envelope-less object at that path throws `StorageObjectAlreadyExistsException`. A loaded object carrying the existing envelope can update it normally.
- `Multiple`: the factory resolves a unique physical identity for every new envelope-less object. The default flat factory uses a GUID.

For `Single`, the default flat factory uses the contract name as its key. Custom factories can derive a key from `Envelope.ObjectInstance` without requiring a prescribed ID property.

Single-object creation is checked while holding the payload lock, so concurrent processes cannot both create the same path. `IEnvelopeStorageIdentityFactory<TContract>.ObjectCardinality` exposes the setting to naming and persistence.

Repository registration preserves a factory registered by the consumer before `AddRepository`.

## Keyed Dependency Injection

Every repository registration creates a keyed dependency graph. The public database key is:

1. `IDbContractConfigDto<TContract>.EnvelopeDICacheKey`;
2. `ContractName` when the first value is blank.

Namespaces and contract versions are not used as DI keys.

Two databases can use the same contract type with different roots and behavior:

```csharp
services.AddRepository<IPerson>(localOptions);
services.AddRepository<IPerson>(archiveOptions);

var local = provider.GetInterfaceDbRepository<IPerson>("LocalPeople");
var archive = provider.GetInterfaceDbRepository<IPerson>("ArchivePeople");
```

The key can also be supplied at registration time when the options object should remain shared or environment-neutral:

```csharp
services.AddRepository<IPerson>(personOptions, "LocalPeople");
```

The keyed graph isolates configuration, repository, cache, serializer, envelope lifecycle, reader/writer, change watcher, migration strategy, and write coordination.

Database-specific encryption can be registered before or after the repository; explicit named encryption replaces the same-key fallback. Storage identity factories can be passed into repository registration:

```csharp
services.AddInterfaceDbAesGcmEncryption("SecurePeople", keyProvider);
services.AddRepository<IPerson>(
    secureOptions,
    storageIdentityFactory: secureIdentityFactory);
```

Repeated registration of the same contract, key, and configuration instance is idempotent. Registering the same contract/key with a different configuration instance throws a clear configuration error.

For backward compatibility, unkeyed services resolve to the first database registered for that contract. Applications with multiple databases should use keyed resolution explicitly.

## Envelope Cache

The cache is currently an in-memory concurrent dictionary abstraction:

```csharp
IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<TContract>>
```

Conceptually, it is the primary equality catalog for envelopes. The logical storage identity is the lookup key, and the result can contain one or more physical envelopes depending on `StorageObjectCardinality`.

```text
logical key -> physical key -> envelope
```

For single cardinality, the logical group contains one physical envelope. For multiple cardinality, the logical group contains zero-based physical identities such as:

```text
john-smith -> john-smith-0
john-smith -> john-smith-1
```

Repository equality queries that can be reduced to the logical storage key should use this cache directly. That gives `O(1 + k)` behavior, where `k` is the number of physical envelopes in the matching logical group.

The envelope cache is intentionally equality-only. It should not evaluate `>`, `>=`, `<`, `<=`, between, prefix, full-text, vector, or other range/similarity predicates. Those belong to the index layer.

During initialization, the file repository scans the data root and stores skeleton envelopes. Physical
activation is concurrency-safe and single-flight: concurrent callers share one scan, and later calls
use the ready fast path. Optional hydration, controlled by `StoragePolicy.HydrateOnInitialize`, is a
separate one-time upgrade so a metadata-only index bootstrap cannot consume a later hydration request.
The dependency-injection graph has one keyed disposable repository owner; unkeyed compatibility
resolutions are non-owning facades over that owner.

If hydration is disabled, envelopes can remain lightweight until query/read time.

When a search-index rebuild already has to materialize every object, the file repository exposes one
initialization/enumeration stream. Index construction therefore performs one payload-deserialization
pass rather than a hydration pass followed by a second enumeration pass. SegmentCore uses the same
shared index-bootstrap contract; plaintext repositories with a valid persistent catalog can stay metadata-only on a
warm catalog. Encrypted repositories rebuild their indexes in memory from authoritative decrypted records.

The envelope metadata catalog is always maintained. Full object instances are retained only when one of these policies allows it:

- `StoragePolicy.ObjectCacheMode` is set to `StrongObject`;
- the concrete storage class has `[StorageCached]`;
- the envelope has `CacheObjectInstance = true`.

The default is metadata-only object caching. A query that materializes an uncached object returns that object to the caller but does not promote it into the envelope cache unless the type or envelope opted in.

## Query And Index Routing

The delegate query path is still pass-through because a compiled `Func<TContract, bool>` cannot be inspected. Indexed queries use expression-based search APIs such as `SearchManyAsync` and `SearchFirstAsync`.

The [index guide](indexes.md) separates contract declarations, property lookup algorithms, resident row storage and restart copies. [Server search](tcp-repository.md#server-side-search) applies the same separation to an admitted TCP partition. Reuse is bounded and independent of a caller's physical connection.

Ordinary search indexes are opt-in with `[SearchIndex]` and `[NotSearchIndexed]`. A `[StorageAccessClaim]` field always includes an exact index. A type-level `[SearchIndex]` indexes eligible scalar root members, and member-level attributes override the inherited default. Nested objects are traversed only when the nested property is explicitly marked with `[SearchIndex]`. Encrypted members are excluded from inherited indexing, and an explicit `[SearchIndex]` plus `[EncryptedStorageField]` combination is rejected.

Each indexed property path owns a property index container. That container can hold more than one internal index:

- exact index for `==`;
- range index for `>`, `>=`, `<`, and `<=`;
- prefix index for ordinal string `StartsWith`;
- optional reverse-codec suffix index for ordinal string `EndsWith`;
- optional adaptive gram index for literal ordinal string `Contains`.

For example:

```csharp
person => person.Age >= 18 && person.Age <= 30
```

routes to the range index registered for `Age`. The index returns physical envelope keys, and the repository materializes those exact envelopes. This avoids returning an entire multiple-cardinality logical group when only one physical object matched an indexed property.

Equality and range should use different mechanisms:

- `Name == "John Smith"` on the storage identity key: envelope cache.
- `Age >= 18`: `Age` range index.
- `Phone.StartsWith("+27", StringComparison.Ordinal)`: `Phone` prefix index.
- `Email.EndsWith("@example.com", StringComparison.Ordinal)`: reversed `Email` suffix index.
- `Name.Contains("ann")`: adaptive gram substring index.
- `Role == "Student"`: `Role` exact index.

The planner normalizes expression trees into indexable access paths and
residual predicates. It supports `==`, range comparisons, explicit ordinal
`StartsWith` and `EndsWith`, literal ordinal `Contains`, `&&`, and `||`.
Compatible lower and upper comparisons on one property become one bounded
range. An `AND` starts with the lowest-cost path and conditionally intersects
additional paths only when estimated object-load savings justify the set work.
The cost model accounts for metadata-only, weak-object, and strong-object cache
modes. An `OR` unions its branches only when every branch has a safe candidate
source; otherwise it scans to avoid false negatives. Unsupported and negative
conditions remain residual predicates when a positive path bounds the search,
and every returned candidate is validated with the complete compiled predicate.

`IIndexManager<TContract>.ExplainSearch` exposes the selected hierarchy,
estimated candidates and cost, index usage, and residual-predicate count without
loading objects. See [Query Planning](query-planning.md).

## Write Path

`FileObjectWriter<TContract>` performs the physical file write.

Both modes now use revision-checked atomic replacement. The writer stages a separate envelope, acquires the migration writer lease and per-payload sidecar lock, reads the committed revision, validates the expected timestamp, serializes to a private `.writing` file, and atomically replaces the live payload. It then publishes the accepted envelope and cache state before releasing coordination. Performance mode retains its weaker flush policy. Disabling sidecar locks is unsupported for logical envelope writes.

## Sidecar Write Locks

Storage write locking is abstracted behind `IStorageWriteLock`. The file-system provider implements it with `SidecarFileWriteLock<TContract>`.

For payload:

```text
<key>.mpk
```

the lock is:

```text
<key>.mpk.lock
```

Lock acquisition uses `FileMode.CreateNew`, which is atomic across processes. Only one process can create the lock file. The lock file is held open with `FileShare.None`.

The lock file is intentionally empty. Its exclusive open handle is the synchronization primitive; persisting diagnostic metadata in every ephemeral lock added measurable latency without contributing to ownership or recovery correctness.

Lock policy lives in `StoragePolicy`:

- `UseSidecarWriteLocks`
- `WriteLockTimeout`
- `WriteLockRetryDelay`
- `StaleWriteLockTimeout`

This lock is primarily for out-of-process synchronization. It serializes writes to the same payload file while allowing writes to different files to proceed independently.

## Revision-Checked Commit

Ordinary saves use exact timestamp equality. Two copies with the same loaded revision cannot both commit. The successful write advances its timestamp with its payload; the rejected caller keeps its old revision and receives a `WriteConflictException<T>`. Readers can read the previous committed payload while a replacement is staged.

Legacy `.ready` proposal recovery remains for stores created by older builds. Revised writes never leave a new unvalidated ready proposal for a later process to commit. Stop old writers before using IDB6. Raw coordinator APIs are an administrative compatibility boundary, not an alternative logical write policy.

## Delete Path

`DeleteAsync` requires the exact persisted object and its expected revision. Detached objects without an envelope throw `StorageObjectNotPersistedException`. Deletion checks the current revision under the same per-payload guard as save, then removes the file. A stale delete cannot remove a newer update, and a stale save cannot recreate a deleted record.

After deletion, the envelope state becomes `Deleted`, the cache entry is removed, and the deleted notification is published. Repeating delete returns `false`. Saving that same storage-aware object throws `StorageObjectDeletedException`; explicit recreation requires a new envelope-less object.

Provider-neutral storage failures use:

- `StorageObjectNotPersistedException`
- `InvalidStorageEnvelopeException`
- `StorageObjectDeletedException`
- `StorageConcurrencyException`
- `StorageOperationException`

Provider-specific exceptions such as `IOException` remain available through `InnerException`.

## Storage Change Watching

File repositories now include a low-level storage change layer.

Abstractions:

- `EnvelopeStorageChange`
- `EnvelopeStorageChangeType`
- `IEnvelopeStorageChangeSource<TContract>`
- `IEnvelopeStorageChangeHandler<TContract>`

File implementation:

- `FileEnvelopeStorageChangeSource<TContract>`
- `FileEnvelopeStorageChangeHandler<TContract>`

The source uses `FileSystemWatcher` against `DataRoot` with subdirectories enabled.

It watches committed payload changes and ignores transient files:

- `*.lock`
- `*.tmp.*`
- `*.pending.*`
- non-payload extensions

Events are debounced using `StoragePolicy.StorageChangeDebounce`.

Repository startup arms the source before the cache walk. It first captures changes by normalized
provider path, reconciles a final filesystem snapshot against both the initial snapshot and the paths
loaded by the repository, then changes from `Capturing` through `Reconciling` to `Live` under the same
callback gate. Reconciliation reads current disk state instead of replaying raw event order, so a
rename followed by recreation or deletion converges to the files that actually exist. Dirty bootstrap
memory is bounded by the number of distinct paths.

Path comparison is selected by a small capability probe against the configured data volume rather
than by operating-system name. This matters because macOS and iOS volumes are commonly
case-insensitive but can be case-sensitive. The source maintains a snapshot of committed payload
length, last-write time, and exact provider-path spelling. The spelling component lets a case-only
rename update the ordinal envelope key on a case-insensitive volume. On watcher error, including
internal buffer overflow, it publishes the error and rescans storage:

- missing snapshot paths emit `Deleted`;
- new paths emit `Created`;
- changed stamps emit `Changed`.

`RescanAsync` exposes the same current-state reconciliation explicitly. The snapshot advances only
after every registered handler succeeds, so a transient read/apply failure remains visible to a later
signal or rescan.

Storage-change delivery is at-least-once. The repository publishes its local notification directly,
and the watcher may publish a duplicate echo. A path-only acknowledgement cannot safely suppress that
echo: another process can commit a newer revision between the local commit and acknowledgement, and
marking that path as handled would lose the external update. `LocalStorageChangeSuppression` and the
path-only acknowledgement hook remain compatibility placeholders until the coordinator can supply an
immutable commit fingerprint. Subscribers must therefore be idempotent.

When watching is disabled, or on iOS where `FileSystemWatcher` is not supported, initialization still
performs its scan/final reconciliation. External mutations after activation require an explicit
`RescanAsync` or a new repository lifetime.

## Storage Change Handling

The handler treats file-system events as signals. The file remains the source of truth.

Behavior:

- `Created` / `Changed`
  - read committed envelope from disk;
  - derive physical cache identity from the actual file name rather than serialized metadata;
  - update envelope cache;
  - publish repository stored/added events as appropriate.
- `Deleted`
  - remove envelope from cache;
  - publish deleted event.
- `Renamed`
  - remove old cache key;
  - read the new payload if valid and make the new file name authoritative;
  - publish removed/stored/added events as appropriate.
- `Error`
  - publishes the watcher error;
  - triggers snapshot reconciliation.

This keeps the envelope cache closer to disk state when another process changes files.

Important limitation: existing object references already held by application code are not automatically replaced. The cache and pub/sub events update; subscribers can react and refresh their references if needed.

## Pub/Sub

`IContractPubSubService<TContract>` exposes repository events:

- added
- removed
- stored
- deleted

The file repository publishes these events for direct writes and for storage watcher changes.

Subscriptions are in-process. They are not a distributed event bus.

## Repository Query Semantics

The public repository exposes the existing internal async result stream through:

- `QueryManyAsync`: streams every match without materializing the complete result set;
- `QueryFirstAsync`: returns the first match or `null`;
- `QuerySingleAsync`: requires exactly one match;
- `QuerySingleOrDefaultAsync`: allows zero or one match and returns `null` for zero.

`QuerySingleAsync` accepts optional factories for the no-match and multiple-match exceptions. `QuerySingleOrDefaultAsync` accepts an optional factory for the multiple-match exception. When omitted, InterfaceDB throws `RepositoryQueryCardinalityException`.

The cancellation token is the second parameter for all query methods. `QuerySingleAsync` and `QuerySingleOrDefaultAsync` enumerate at most two matches because a second result is sufficient to establish a cardinality violation.

The original `QueryAsync` method remains as a compatibility alias for first-or-default behavior.

## Storage Policy

`StoragePolicy` is the provider-neutral runtime-policy boundary. It supplies a named hardware
profile plus repository-level behavior:

- write and read concurrency;
- notification publishing;
- envelope metadata caching;
- selective object retention in cache;
- single-buffer vs stream write;
- writer semaphore;
- sidecar locks;
- stale lock handling;
- initialization hydration;
- file watcher behavior;
- maximum stored-object byte admission.

The policy is supplied through `IDbContractConfigDto<TContract>.StoragePolicy` or overridden at
registration. The file provider consumes the applicable file, lock, watcher, concurrency, and
cache members directly. SegmentCore uses the shared concurrency/cache/notification intent and
resolves the hardware profile into `SegmentCoreRepositoryOptions`, which owns physical stripe,
queue, read-window, transaction, checkpoint, and compaction settings. Explicit provider options
take precedence. This keeps the core abstraction independent of SegmentCore's storage format while
ensuring every effective physical setting is public and observable.

## Migration Tool

The InterfaceDB Maintenance Tool, currently hosted by the backward-compatible `MigrationTool` project, creates versioned contract baselines and migration stubs and can run explicit File-provider encryption rotation.

Each generated baseline also contains `.interfacedb-baseline`, an immutable identity manifest recording the logical contract name, storage version, and fully qualified interface name.

## Contract Analyzer

`Idb.Analyzers` targets `netstandard2.0` and uses Roslyn 5.9. Run it in a compatible compiler host: this repository selects .NET SDK 10.0.401 or a newer compatible feature band in `global.json`. IDEs must supply a compatible Roslyn host too. Older hosts can report `CS9057` and skip diagnostics; CI treats that warning as an error. These contract checks run during both Debug and Release compilation, with no runtime execution in the database.

It compares `[StorageScope]` interfaces with the committed baseline manifests:

- `IDB001` warns when a recorded interface was removed, renamed, or moved;
- `IDB002` warns when a storage contract has no baseline manifest;
- `IDB003` warns when an existing baseline's `VersionTag` was edited;
- `IDB004` warns when a manifest cannot be interpreted.

This tooling does not prevent deliberate schema changes. It requires them to follow the intended workflow: create a new versioned baseline, retain the previous contract identity, and provide a migration.

Baseline folders look like:

```text
Contracts/
  Person/
    v1_0_0/
      IPerson.cs
    v1_0_1/
      IPerson.cs
```

Migration stubs are generated between adjacent versions:

```text
Migrations/
  Person/
    Person_v1_0_0_To_v1_0_1_Migration.cs
```

The tool can:

- create initial baselines;
- increment versions;
- copy previous baselines into new version folders;
- update namespaces and `VersionTag`;
- scaffold missing adjacent migrations.

## Runtime Migrations

Runtime migration abstractions exist:

- `IMigration`
- `IMigrationStrategy<TContract>`
- `FileSystemLazyMigrationStrategy<TContract>`
- `FileSystemEagerMigrationStrategy<TContract>`

Strategies can be configured as:

- `None`
- `Lazy`
- `EagerStrict`
- `EagerTolerant`

Before eager migration, the repository acquires a contract-wide migration scope:

1. prevent new writers from registering;
2. wait for registered writers to finish;
3. drain completed pending proposals;
4. migrate committed payloads;
5. release waiting writers.

Migration now reads the plaintext envelope header separately from the object body, preserves the envelope cache key, applies the migration chain to the body, and writes the result through the normal coalescing writer.

Migration chains follow these rules:

- every migration target must be greater than its source;
- only one migration may be registered for a source version;
- each stored version must have a complete path to `ActiveVersion`;
- migration state is serialized between each step, allowing multi-step chains;
- legacy storage is deleted only after the complete chain is persisted successfully.

Migration failures use:

- `MissingMigrationException`
- `AmbiguousMigrationException`
- `InvalidMigrationDefinitionException`
- `MigrationExecutionException`

`EagerStrict` rolls back target payloads written during a failed initialization batch and propagates the failure. `EagerTolerant` retains unchanged legacy payloads when a chain is missing or migration code fails.

Lazy migration begins from the skeleton envelope and provider locator. It reads the raw stored payload, applies the complete chain, and only then materializes the active contract. Legacy envelopes are deliberately excluded from startup cache hydration under the lazy strategy.

Runtime migration chains, strict rollback, tolerant retention, lazy conversion, and generated adjacent-version contracts have executable coverage. Remaining production work is operational: richer per-record diagnostics, a dry-run/report mode, backup integration, and longer multi-platform upgrade/rollback soaks.

## Demo Storage

The demo storage project centers on `Person`.

Version `1.0.0`:

- `Id`
- `Name`
- `Age`
- `Role`

Version `1.0.1` adds:

- `Surname`

Runtime implementations:

- `Student`
- `Employee`

The console app writes 500 sample records, then queries and streams results through the repository/index manager.

## Benchmarks

Benchmarks compare InterfaceDB file writes against:

- embedded SQLite through direct `Microsoft.Data.Sqlite` commands;
- embedded SQLite through Dapper;
- SQL Server raw commands;
- Dapper;
- EF Core.

The embedded SQLite production gate is zero-service and runs by default. SQL Server comparisons remain opt-in because they require an external connection.

Benchmark boundaries are reported explicitly. Repository query comparisons return complete objects for every engine and validate their fields; scalar SQL payloads are not substitutes. `MetadataOnly` is the canonical fresh managed object-materialization mode, while `StrongObject` measures a hot InterfaceDB object cache. Raw SegmentCore `byte[]` probes and their provider-open timings are storage-layer diagnostics and must not be presented as object-query results; those raw-provider open timings end before a first application object is materialized. The file-provider production-gate startup metric is different: InterfaceDB deserializes stored objects while rebuilding indexes, whereas the relational counterparts only open connections.

## Current Guarantees

The current system provides:

- storage-aware contract objects;
- file-backed persistence;
- flat versioned file layout;
- MessagePack payloads;
- envelope cache;
- exact, range, prefix, suffix, and ordinal contains indexes;
- cost-aware expression query planning;
- sidecar write locking and migration writer leases;
- recoverable proposal-file commit;
- external file create/update/delete/rename reconciliation;
- in-process pub/sub notifications;
- baseline/migration scaffolding and eager/lazy runtime migration;
- context-bound AES-GCM envelope encryption, selected-field encryption, File full-store rotation, and compare-before-replace rotation on read;
- encrypted-field exclusion from index derivatives;
- bounded stored-object admission and hardened SegmentCore restore admission;
- contract baseline analyzer diagnostics;
- clean solution build.

## Current Non-Goals / Roadmap Boundaries

The current system does not yet provide:

- distributed event bus;
- stable aliases for persisted concrete runtime type names;
- cross-contract or cross-store transactions;
- detection of a coordinated rollback of both stored data and the trusted witness;
- persistent full-text, fuzzy, or vector indexes;
- replication, remote query transport, or distributed transactions;
- automatic replacement of all object references held by user code after external file changes.

See `documentation/roadmaps.md` for roadmap and gap tracking.

## Verification State

Current practical verification:

- `dotnet build InterfaceDB.sln --no-restore`
- console smoke run through `InterfaceDb.ConsoleApp`
- Visual Studio / `dotnet test` tests through `InterfaceDb.Tests`
- integration harness scenarios through `InterfaceDb.IntegrationTests`

`InterfaceDb.Tests` and `Idb.Analyzers.Tests` are VS-discoverable MSTest projects. `InterfaceDb.IntegrationTests` is an executable end-to-end harness. Together they verify:

- a single save creates a readable payload and leaves no lock or pending-write artifacts;
- two child processes with the same loaded revision produce one accepted write and one conflict;
- initialization commits the newest abandoned ready proposal and removes superseded proposals;
- eager migration drains old-version proposals, migrates the newest value, preserves the key, and writes to the active version directory.
- watcher create/update/delete/rename and rescan behavior;
- exact/range/prefix/suffix/contains index correctness and maintenance;
- multi-step, strict, tolerant, and lazy migration behavior;
- context-bound encrypted round trips, context-mismatch/tamper rejection, field proxies, File full-store rotation, and SegmentCore read-driven replacement;
- default rejection of contextless encrypted frames and non-IDB typeless payloads, plus frozen per-contract runtime-type allowlists;
- encrypted-field index exclusion, encrypted-repository catalog purge, and registration-order independence;
- stored-object size limits and SegmentCore restore inventory, quota, link/reparse, and free-space checks;
- keyed database isolation, cardinality, bulk failure reporting, and object cache modes.
