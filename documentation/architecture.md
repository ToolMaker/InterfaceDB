<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB Architecture

For the source build, see [the feature and API map](current-source.md). For existing preview.24 databases, read [the upgrade requirements](current-runtime.md).

InterfaceDB is a source-available interface database for .NET. A versioned C# interface defines the contract. Application services save, query and subscribe through repository abstractions. An envelope carries the metadata a provider needs to reconstruct the saved implementation.

InterfaceDB has three persistent local storage providers and an in-memory repository. File favors independently inspectable object files, file watching, and file-oriented migrations. SegmentCore favors dense append-only storage, atomic bulk transactions, checksummed WAL recovery, checkpointed primary locators, and bounded compaction. Atlas partitions storage by physical-key prefixes with independent writer groups. Memory holds committed snapshots in process and can use named backing repositories. All four use the repository and query/index abstractions.

See the [licensing guide](licensing.md) for the terms of this source tree. Optional composition modules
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

Register repositories at the application's composition root. For example,
`AddRepository<TContract>` and `AddFileRepository<TContract>` handle the file
repository, including the sidecar write lock and file change handler. Use the file, memory,
[SegmentCore](segment-core-storage-provider.md), [Atlas](atlas-storage-provider.md),
[block or ordered-tree](ordered-tree-and-blocks.md) or [TCP](tcp-repository.md)
registration for the provider you want. These registrations compose storage, serialization,
indexing, lifecycle and any provider-specific maintenance services. A repository name
selects a keyed service. A wrapper should forward the operations it supports, including
commit confirmation, conditional batches and index catalog access. The common
embedded record session covers reads, writes and batch admission. A provider
can support those without implementing historical edit leases or a persistent
search catalog. Atlas and SegmentCore supply both additional capabilities.

A memory repository has no file to open. Use a repository key to read the record.
Its legacy `IObjectReader<T>.ReadAsync(FileInfo, ...)` entry point throws
`NotSupportedException`.

| When extending a provider | What the application can rely on |
| --- | --- |
| Supply an `IDurableFileSystem` | The supplied file system reports its volume. Unknown volumes take the conservative path. A supported volume alone never authorizes a weaker flush. |
| Customize reads | `SegmentCoreReadOptions.PhysicalReader` and `AtlasCoreOptions.PhysicalReader` select the reader for physical log operations. The query window reader is independent. |
| Replace the Titan or Orion cache | Supply `CacheFactory` on the options, or register `IPageCacheFactory` by repository key or globally, in that order of precedence. Each open needs a fresh cache. Never share pages across files or compaction generations. Invalidate observations on eviction and clear. |
| Supply a custom encryptor | `IEncryptor.IsPassthrough` defaults to false. Only return true for a genuine identity transform. An encryptor decorator must reflect the behavior of the complete chain. Protected fields reject a pass-through provider. |
| Replace conflict handling | Keep `ComparesRevisionsOnly` false unless the revision comparison is the entire decision. A custom policy needing record contents must receive them. |
| Combine local and remote repositories | Implement `IResilientCompositionPolicy<TContract>` and set a read preference. A synchronization provider can implement `GetSummaryAsync` to read a checkpoint, dirty count and optional key in one consistent observation. Existing providers use the snapshot fallback. |

### Collection ownership and read costs

Forward the existing collection when ownership and representation permit. Take one
bounded snapshot before accepting caller-owned, mutable input for asynchronous work.
Retain separate copies of mutable grants and editable records where sharing could
expose an unsaved edit to a different caller. An object reference alone does not
establish exclusive ownership.

The built-in synchronization store answers a summary in expected constant time and
constant extra space. A provider using the fallback may still materialize all dirty
keys. For indexed enumeration, [declare page ownership](data-access-policies.md)
only when the caller may retain that page after the next read.

Returning *r* application objects costs at least O(*r*) work. Fully instrumented
setters can defer change tracking until first use. Ordinary auto-properties need
a baseline to detect edits during a later save. Removing that baseline would
silently skip updates.

## File Layout

Flat layout:

```text
Data/
  1.0.0/
    <key>.mpk
```

The active version comes from contract config, usually `IDbContractConfigDto<TContract>.ActiveVersion`. Sharded directory layouts were removed from the active implementation because they added migration and operational complexity before the storage model was stable.

## Serialization

`BinaryObjectSerializer<TContract>` reads and writes typed `IDB6` MessagePack envelopes.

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

Unframed typeless data and other envelope versions are rejected. The current header
includes the revision used by conditional writes. The body carries the cache flag,
encrypted field dictionary, optional opaque metadata (up to 64 KiB) and object data.

`IEnvelopeMetadataRepository<TContract>.SaveWithExtensionMetadataAsync` is the supported way to write extension metadata. It accepts a detached candidate and either a provider-issued exact cache key for an update or `null` for an insert. Staging remains internal, so callers cannot skip exact-key validation. Validation failures before staging leave the candidate detached; after staging begins, the candidate is consumed even when the provider write fails. Existing-key metadata writes require an explicit `EnvelopeWriteCondition`; the provider checks revision and metadata under the same write guard as the payload commit. See [Envelope revisions](envelope-revisions.md).

Application schema upgrades use the [migration codec](migrations.md) of the registered
serializer. They operate on records in the current storage format.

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

Repository decryption accepts only `IDBE` v3 with matching associated data. The
standalone encryptor has its own purpose and cannot substitute for a record context.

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
Field encryption binds each value to its repository, final record key and declared
field name using the existing context-bound encryptor frame. The outer envelope format is unchanged.
See [encrypted field identity](security.md#encrypted-field-identity). Custom lifecycles must
receive a trusted repository context factory and implement the field-binding capability when
provider key allocation can change the initial key.

Field-only encryption protects only values selected with `[EncryptedStorageField]`. It does not encrypt `ExtensionMetadata` or other envelope fields. Use whole-envelope encryption when extension metadata is sensitive.

Encrypted fields are excluded by default. [Explicit protected indexing](storage-text-search.md#search-protected-fields-deliberately) requires both a property index and consent on the encryption attribute. The application receives a compiler warning. Eligible embedded providers authenticate and encrypt the complete catalog before persistence. Encrypted repositories without that opt-in discard plaintext catalogs and rebuild in memory.

The attribute argument is a profile label, not a secret. The repository's registered encryptor performs field encryption; the persisted label does not select a separate key resolver.

An encrypted repository requires authenticated records from the first write.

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
        RotationMode = EncryptionRotationMode.ReencryptOnRead
    });
services.AddRepository<IPerson>(options);
```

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
```

The `MigrationTool` CLI provides application scaffolding and File key rotation for supported formats.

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

In the embedded catalog, equality on a logical storage key takes expected `O(1 + k)` work for `k` matching physical envelopes, assuming bounded keys. This describes candidate lookup. It excludes authorization and materialization.

The TCP repository key directory can check one exact physical key in expected `O(1)` time. For multiple cardinality, the first `RepositoryKeyDirectory.Matches` enumeration that needs suffixes builds a sorted set of `n` known keys in `O(n log n)` time and `O(n)` extra space. Later queries walk the relevant interval in `O(log n + c)` time for `c` candidate keys, including any rejected suffixes. Adds and removes maintain the set in `O(log n)` until the directory is reset.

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

For [repeated local reads](configuration.md#repeated-local-reads), a positive
`ScalarSnapshotBudgetBytes` and explicit `StrongObject` mode allow a private
copy of eligible scalar data. The template belongs to the committed snapshot
that created it. Each new revision has an independent snapshot. Eviction drops
the template and preserves the encoded value. The repository's existing rules
for publication, conflicts, notifications and recovery still apply.

## Query And Index Routing

A [typed page](query-pages.md) starts with the caller's choice of one result or grouped views. InterfaceDB binds the current arguments and permissions, reuses a compatible structural plan and resolves [physical index rules and the final traversal](pagination-strategies.md) independently. The final page is cut after eligible matches have been combined in the requested order. Seek uses boundary tuples. Rank and offset identify positions. Checkpoints keep sparse boundaries in a validated view. Retention keeps ordered references and evidence for reuse, including any application-defined page lengths. The repository releases the request's locks and leases before the application consumes a page.

[Query providers](query-providers.md) separate embedding generation, nearest-neighbour selection, optional ranking and navigation. The engine enforces eligibility before top-k. A [concrete implementation](query-pages.md#query-a-concrete-implementation) can narrow the authorized population further.

Both `Query*` and `Search*` accept [expressions over indexed members](indexed-filters.md). Validation runs before planning. The engine can use an index or recheck candidates with a compiled predicate. A delegate in LINQ `Where` on the returned stream runs in the application.

The [index guide](indexes.md) separates contract declarations, property lookup algorithms, resident row storage and restart copies. [Server search](tcp-repository.md#server-side-search) applies the same separation to an admitted TCP partition. Reuse is bounded and independent of a caller's physical connection.

Ordinary search indexes are opt-in with `[SearchIndex]` and `[NotSearchIndexed]`. A `[StorageAccessClaim]` field always includes an exact index. A type-level `[SearchIndex]` indexes eligible scalar root members, and member-level attributes override the inherited default. Nested objects are traversed only when the nested property is explicitly marked with `[SearchIndex]`. Type-level discovery skips encrypted members. An explicit index on a protected field also requires `AllowSearchIndex = true`. Review [protected derivatives](storage-text-search.md#search-protected-fields-deliberately).

Each indexed property path owns a property index container. That container can hold more than one internal index:

- exact index for `==`;
- range index for `>`, `>=`, `<`, and `<=`;
- prefix index for ordinal string `StartsWith`;
- optional reverse-codec suffix index for ordinal string `EndsWith`;
- optional adaptive gram index for literal ordinal string `Contains`
- [full-text postings](storage-text-search.md#words-and-filters) for normalized words and word prefixes
- [vectors](storage-text-search.md#register-an-embedding-model) for nearest-neighbour selection with an application model.

## Editing and publication in the source build

The application receives an object bound to its originating repository. [Change tracking](unchanged-saves.md) is local to that object. A clean draft can bypass the write entirely. An explicit save still enters the coordinator and can compare a proposed encoding with the stored revision. A [queued write](repository-write-queue.md) separates submission from its eventual outcome.

A compatible [serializer can capture indexed scalars](scalar-envelope-processing.md) while encoding. Committed values feed the live indexes. A rejected proposal cannot publish new membership. [Compression and lazy fields](storage-text-search.md#compression-and-lazy-access) allow an eligible read or unrelated edit to reuse encoded data. Restart catalogs are derived data with a separate publication policy.

### Scalar planning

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

The File coordinator recovers complete `.ready` proposals under the write lock. A revision-checked replacement stages its bytes and validates its precondition before publication. Use the repository for ordinary writes so that the conflict checks apply.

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

Storage-change delivery is at-least-once. Subscribers must handle duplicates.
A notification from the local repository and an event from the file watcher
can refer to the same write. Suppressing a later event by path alone could
hide an external commit at that path.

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
- default encrypted-field exclusion and explicit protected derivatives;
- bounded stored-object admission and hardened SegmentCore restore admission;
- contract baseline analyzer diagnostics;
- clean solution build.

## Current Non-Goals / Roadmap Boundaries

The current system does not yet provide:

- distributed event bus;
- stable aliases for persisted concrete runtime type names;
- cross-contract or cross-store transactions;
- detection of a coordinated rollback of both stored data and the trusted witness;
- a general fuzzy or phrase query language. [Word and vector search](storage-text-search.md) work with explicitly declared modes.
- distributed transactions. [TCP](tcp-repository.md) and [peer synchronization](peer-replicated-repository.md) have their own consistency contracts.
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
- rejection of contextless ciphertext and unsupported MessagePack envelopes, plus frozen per-contract runtime-type allowlists,
- protected index consent, plaintext catalog purge, and registration-order independence;
- stored-object size limits and SegmentCore restore inventory, quota, link/reparse, and free-space checks;
- keyed database isolation, cardinality, bulk failure reporting, and object cache modes.
