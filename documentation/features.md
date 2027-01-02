<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Feature Guide

[Run a complete example](guide/source-catalogue.md) · [Choose the right API](current-source.md) · [Release history](#release-history)

The first part describes the source build. The [preview.24 walkthrough](guide/getting-started.md) uses the earlier package API. Use the [namespace map](namespace-hierarchy.md) when updating existing applications.

## Interface-First Persistence

InterfaceDB stores objects through interfaces instead of requiring a base entity class. A contract interface is the storage boundary:

```csharp
[StorageScope(VersionTag = "1.0.0")]
public interface IPerson : IStoredContract<IPerson>
{
    string Name { get; set; }
}
```

This allows one repository to store multiple concrete implementations together:

```csharp
public sealed class Student : IPerson { /* Course plus IPerson members */ }
public sealed class Employee : IPerson { /* Department plus IPerson members */ }
public sealed class SeniorCitizen : IPerson { /* Discount card plus IPerson members */ }

IRepository<IPerson> people = ...;

await people.SaveManyAsync(new IPerson[]
{
    new Student { Name = "Jane", Course = "Physics" },
    new Employee { Name = "John", Department = "Engineering" },
    new SeniorCitizen { Name = "Mary", DiscountCardNumber = "SC-1042" }
});
```

Each envelope records its concrete type. Reading through `IRepository<IPerson>` therefore returns a mixed `IPerson` collection whose enrolled runtime objects are still `Student`, `Employee`, and `SeniorCitizen`. The default allowlist covers concrete implementations in the contract assembly; pass an explicit `StoredRuntimeTypeAllowlist<IPerson>` when they live elsewhere. See [Storing Multiple Concrete Types](polymorphic-storage.md).

## Envelopes

Every persisted object has an envelope. The envelope carries:

- storage key;
- version tag;
- provider location;
- concrete implementation type;
- deletion state;
- per-object cache preference;
- encrypted field values.

The application works with the object, while the object retains its envelope reference for future saves and deletes.

## Storage Identity

Storage identity is resolved by `IEnvelopeStorageIdentityFactory<TContract>`.

Built-in identity/key options include:

- GUID v7 file keys;
- in-memory sequential `int`;
- in-memory sequential `long`;
- in-memory sequential `BigInteger`;
- custom factories from application code.

The consumer does not need to add an `Id` property unless the application wants one.

## Cardinality

`StorageObjectCardinality.Single` means one object is allowed for a logical identity. A detached duplicate create fails.

`StorageObjectCardinality.Multiple` means many physical objects can share one logical group. The physical keys use zero-based suffixes:

```text
john-smith-0
john-smith-1
john-smith-2
```

## Repository API

| Task | Entry points |
| --- | --- |
| Open, insert, update and delete | `InitializeAsync`, `SaveAsync`, `SaveManyAsync`, `ExistsAsync`, `DeleteAsync` |
| Track a returned object | [`IsChanged`, `PersistChangesAsync`, `RejectChangesAsync`](unchanged-saves.md#checking-an-object-while-editing) |
| Submit writes without waiting inline | [`IRepositoryWriteQueue<T>` and completion tasks](repository-write-queue.md) |
| Look up a logical key or a batch of physical records | `QueryManyByStorageKeyAsync`, `QueryFirstByStorageKeyAsync`, [`GetByRecordIdsAsync`](record-batches-and-tcp-tracing.md) |
| Query one or many records | `QueryAsync`, `QueryManyAsync`, `QueryFirstAsync`, `QuerySingleAsync`, `QuerySingleOrDefaultAsync` |
| Browse a scalar, word, vector or Boolean query | [`QueryPageAsync` with `match` or `branches`](query-pages.md) |
| Go to a numbered page or change an index or final page policy | [Strategy guide](pagination-strategies.md) · [Measured costs](pagination-measurements.md) |
| Request indexed search | `SearchManyAsync`, `SearchFirstAsync`, [`SearchIndexesAsync`](storage-text-search.md#query-once) |

Use [expressions over indexed properties](indexed-filters.md) for repository predicates. Apply arbitrary delegates on the returned stream with LINQ `Where`. `First` can stop early. `Single` checks for a second match.

## Type-Specific Queries

When one contract has multiple implementation types, generic query overloads can narrow by concrete type:

```csharp
await foreach (var employee in people.SearchManyAsync<Employee>(x => x.Age >= 30))
{
}
```

## Search Indexes

Select ordinary search indexes with attributes. A `[StorageAccessClaim]` criterion also requires an exact index.

```csharp
[StorageScope(VersionTag = "1.0.0")]
[SearchIndex]
public interface IPerson : IStoredContract<IPerson>
{
    [SearchIndex(SearchIndexMode.Exact
        | SearchIndexMode.Prefix
        | SearchIndexMode.Suffix
        | SearchIndexMode.Contains)]
    string Name { get; set; }
    int Age { get; set; }

    [NotSearchIndexed]
    string Notes { get; set; }
}
```

Type-level indexing skips encrypted properties. A protected member needs its own `[SearchIndex]` and `[EncryptedStorageField(AllowSearchIndex = true)]`. Understand [what the index exposes](storage-text-search.md#search-protected-fields-deliberately) before opting in. Eligible SegmentCore and Atlas stores can encrypt the entire mixed restart catalog.

| Search | Meaning |
| --- | --- |
| `Exact` and `Range` | Match a whole value or comparable bounds |
| `Prefix`, `Suffix` and `Contains` | Find ordinal string starts, endings or substrings |
| [`FullText`](storage-text-search.md#words-and-filters) | Match normalized words, all or any, with optional word prefixes |
| [`Vector`](storage-text-search.md#register-an-embedding-model) | Choose nearest eligible records with the configured model and metric |

Use [typed pages](query-pages.md) for a resumable list or a grouped page with one continuation. The engine can seek, read by rank, traverse an offset, use checkpoints or reuse a bounded selection. [Choose the vector index and paging policy](query-providers.md) in DI. Use [combined search](storage-text-search.md#query-once) to preserve the evidence for each clause. The [catalogue walkthrough](guide/source-catalogue.md) shows how one product appears in three mode views while sharing a single entity. Large strings can also use [field compression and lazy reads](storage-text-search.md#compression-and-lazy-access).

Use the explicit ordinal overloads when routing string operations through the
radix indexes:

```csharp
person => person.Phone.StartsWith("+27", StringComparison.Ordinal)
person => person.Email.EndsWith("@example.com", StringComparison.Ordinal)
person => person.Name.Contains("ann")
person => person.Name.Contains("ann", StringComparison.Ordinal)
```

The one-argument `Contains` overload has ordinal semantics in .NET and is
indexable. For `StartsWith` and `EndsWith`, use the explicit ordinal overload;
their one-argument overloads are culture-sensitive and therefore fall back to
a scan. Ignore-case and culture-aware string operations are not routed through
the ordinal indexes.

The planner estimates live candidate counts, starts with the least expensive
access path, and intersects additional indexes only when the projected saving
outweighs the set-operation cost. It unions safe `||` branches and treats
unsupported or negative conditions as residual predicates when a positive
index can still bound the search.

Resolve `IIndexManager<TContract>` to inspect a plan without executing it:

```csharp
var explanation = indexManager.ExplainSearch(
    person => person.Role == "Student" && person.Age >= 18);

Console.WriteLine(explanation.PlanText);
```

See [Query Planning](query-planning.md) for the complete routing rules.

## Object Caching

The envelope metadata catalog is always maintained. Full objects are not cached by default.

Opt into object retention with:

- `[StorageCached]` on a concrete storage class;
- `object.Envelope.CacheObjectInstance = true`;
- storage policy override for database-wide object retention.

This lets the application cache hot object categories without hiding full-object memory use by default.

## Storage Providers

Use the same repository contract with several [storage layouts](guide/storage.md).

- [Memory](memory-repository.md) holds committed records in process. Optional backing repositories support write-through and write-behind.
- [Atlas](atlas-storage-provider.md) partitions records across storage groups.
- The experimental [Titan and Orion](../src/InterfaceDB.Storage.Blocks/README.md) adapters expose block and ordered-tree stores.

- The file provider stores each object as an independent file and supports file watching, file-oriented migrations, and cross-process last-operation-wins coordination.
- The SegmentCore provider stores checksummed frames in append-only striped segments and adds atomic bulk transactions, mutation-WAL recovery, full/delta checkpoints, integrity verification, bounded automatic compaction, point-consistent backup, and quota/free-space/inventory-checked restore.

Provider-neutral `StoragePolicy` hardware profiles resolve into complete, inspectable SegmentCore
stripe, queue, read, durability, checkpoint, and compaction settings. Explicit
`SegmentCoreRepositoryOptions` retain final precedence for provider-specific tuning.

Register SegmentCore with `AddSegmentCoreRepository<TContract>`. Existing exact, range, prefix, suffix, contains, query-planning, encryption, cache, notification, and polymorphic behavior remains above the provider boundary. See [SegmentCore Storage Provider](segment-core-storage-provider.md).

## Durability Modes

For the file provider, `StorageDurabilityMode.Performance` writes canonical files directly and is the default. It is intended for low-latency local data where the application accepts weaker interrupted-write behavior.

`StorageDurabilityMode.Durable` writes a recoverable proposal, publishes it through a ready state, coordinates other processes, and drains abandoned completed proposals at initialization. It is slower because every object remains an independently published file.

Neither mode replaces backups or operating-system access controls. See [Current Performance Results](performance-results.md) for measured tradeoffs.

## File Change Awareness

The file provider can watch its data root. It handles:

- created files;
- changed files;
- deleted files;
- renamed files;
- watcher errors and buffer overflow through rescan.

Local writes are acknowledged so the repository does not duplicate its own notifications.

## Notifications

The repository can publish in-process events:

- added;
- stored;
- removed;
- deleted.

These are application notifications, not a distributed event bus.

## Migrations

Runtime migration strategies:

- `None`
- `Lazy`
- `EagerStrict`
- `EagerTolerant`

Migration chains are version-to-version. If a stored object is behind the active version, InterfaceDB walks each migration step until the active version is reached.

## Encryption

Supported security features:

- context-bound `IDBE` v3 whole-envelope encryption with AES-GCM;
- rejection of unbound encrypted fields and unsupported frames,
- key-aware encrypted payloads and historical key lookup;
- compare-before-replace re-encryption on read for both providers and forced full-store rotation for the File provider;
- named encryption registration that is independent of repository-registration order;
- Windows Credential Manager key store;
- field-level encryption with default index exclusion and [explicit protected indexing](storage-text-search.md#search-protected-fields-deliberately),
- `MessagePackSecurity.UntrustedData`, typed `IDB6` records and frozen per-contract runtime-type allowlists,
- `StoragePolicy.MaximumStoredObjectBytes`, 256 MiB by default.

See [Security And Encryption](security.md).

## Tooling

`MigrationTool` currently acts as the InterfaceDB maintenance CLI. It can:

- create contract baselines;
- increment baseline versions;
- scaffold migrations;
- run encryption rotation.

`Idb.Analyzers` protects versioned contract identities through Roslyn diagnostics.

See [Contract Versioning And Migrations](migrations.md) for the supported workflow and deployment checklist.

## Release history

Earlier versions keep the terms and behavior that shipped with them. See [all previews](preview-history.md) and [current licensing](licensing.md).

## Preview.24

[Preview.24](preview24-release-notes.md) adds [ordered reads by record ID](record-batches-and-tcp-tracing.md),
opt-in [concurrent updates](tcp-transport.md#concurrent-update-leases) for compatible shared journals and
[writable partial availability](storage-migration-admission.md) during provider transfers. Upgrade TCP clients and hosts together.

## Preview.23

[Preview.23](preview23-release-notes.md) adds typed [server-side searches](tcp-repository.md#server-side-search), optional password login per TLS connection and bounded reads for eligible multi-object edits. [Protected record access](tcp-record-access.md) uses v2 proofs. Rebuild both ends.

[Configure an index](indexes.md) independently for each property, database registration and TCP alias. Choose the lookup algorithm and the in-memory row repository with separate factories. [Saving restart data](local-search-indexes.md) is a separate choice. [Memory](memory-repository.md) adds opt-in scalar snapshots and delivery batches.

## Preview.22

[Preview.22](preview22-release-notes.md) introduced RadixForge 1.2.0 in the managed core. See the [indexed read and write benchmarks](radixforge-sql-20261221.md).

## Preview.21

[Preview.21](preview21-release-notes.md) introduced [Memory repositories](memory-repository.md),
[injectable notification handlers](repository-notifications.md#inject-a-local-handler),
[host-controlled TCP record access](tcp-record-access.md) and [network managers](network-managers.md).
The [module guide](engine-modules.md) shows how the engine and storage packages fit together.

## Account access and storage protection in preview.20

Configure [access per interface](repository-access.md) for private, membership or shared
data. Managed repositories separate device caches by account and approved dataset.
Use [scoped encryption and key migration](scoped-encryption.md) to protect each dataset
with its own key ring. [Security maintenance](security-maintenance.md) covers rollback
verification, backup, restore checks and trusted witnesses.

## Linked local reads in preview.19

Use a [named relationship](relationships.md) to select matching pairs or return only the sources
with a matching target. Declare the link on a contract property with `[StorageRelationship]` or
select two specific registrations with `AddRelationship`. Existing exact indexes can serve both operations. Independent stores
retain their providers, serializers, versions, permissions and notifications.

## All modules under MIT — preview.17

This section describes the release history. See [licensing and attribution](licensing.md) for the current source tree.

The formerly commercial implementations now ship as optional public packages:

- [Atlas](atlas-storage-provider.md): prefix-partitioned storage and independent maintenance.
- [Local/remote repositories](local-remote-repositories.md): per-repository read preference,
  offline writes, client-owned reconnect and disposable subscriptions.
- [Server-managed setups](server-managed-setups.md): approved client configuration, version
  authority and scoped access, with File, SegmentCore and Atlas adapters.
- [Peer replication](peer-replicated-repository.md): local storage with relay-assisted
  reconciliation, selectable join history and resume behavior.
- [Provider migration](storage-migration.md) supports resumable startup handover,
  writable partial availability for admitted records and verified cleanup.
- [Conflict resolution](conflict-resolution.md): opt-in three-way merge over retained edits.

The [preview.17 release](preview17-release-notes.md) made these modules available under MIT.
Use the [current package guide](engine-modules.md#what-to-install) to select modules.
Sponsorship is optional. gRPC transport remains roadmap work.

## Tenant and group access policies — preview.13

The `IDataAccessPolicy` composition separates authentication, operation permission and data
selection. Choose private-user, claim-based tenant/group, unrestricted or custom policies per
server registration. Interface-declared ownership fields can be checked against validated JWT
claims before an entire write batch commits; they also receive exact query indexes automatically.
Bounded partition indexes accelerate scoped reads without caching permission grants. Keyed DI,
shared serializers, scope-bound notifications/caches and explicit migration are covered in the
[data-access guide](data-access-policies.md). See [measured costs and validation](access-policy-production-20261028.md).
Embedded applications can run without a token. These policies first shipped in preview.13.
For current deployments, follow the [preview.24 upgrade steps](preview24-release-notes.md)
on the client and host.

The [public package overview](../Idb.Libraries/README.md) explains the current behavior with examples. [Preview.10](preview10-release-notes.md) added subscription readiness, repository running-version reporting, provider revision-clock injection and SegmentCore migration corrections. It included preview.9's context-bound encrypted writes, default rejection of legacy typeless payloads, stored-object size admission, encrypted-index isolation, deterministic named-encryption registration, and hardened SegmentCore restore. See the [preview.9 release notes](preview9-release-notes.md) for migration and rollback.
