# InterfaceDB preview changes

[InterfaceDB](../README.md) · [Getting started](guide/getting-started.md) · [Latest upgrade guide](preview25-release-notes.md) · [NuGet versions](https://api.nuget.org/v3-flatcontainer/interfacedb/index.json)

Choose your current version, then read the changes in order up to your target. The first NuGet release was preview.3. Preview.1 was a GitHub prerelease, preview.2 appears in upgrade testing and the preview.9 source changes shipped in preview.10. Through preview.25, 22 versions were published on NuGet.

## Preview.25

The [preview.25 release](preview25-release-notes.md) includes [20 verified NuGet packages](preview25-validation.md). It adds optional local analytics and separates the default MessagePack provider. Rebuild applications for the new namespaces and indexed filters. Review the changed distribution terms, write guarantees and the [preview.24 baseline](preview24-validation.md).

[Interface DB Designer](studio.md) remains a source application. Open a C# folder and select namespace branches to compare relationships.

## Upgrading from preview.23

Match client and host versions for the new TCP lease protocol. Before connecting an
existing store, finish pending changes, keep a complete backup and verify its
[required formats](current-runtime.md). See the [upgrade checklist](preview24-release-notes.md#upgrade-from-preview23).

## Studio source changes in preview.24

[Studio](studio.md#enable-layers-per-registration) now prepares approved report fields once per registered name and uses keyed dependency injection to find the right schema. Two stores that use the same interface can still expose different fields. Studio checks access on every request, including cache hits.

In a four-interface Windows sample over an authenticated local TLS connection, the three-row cart took 14–17% less time to load and the catalogue took 9–12% less. The local viewer that reused its host showed no meaningful change. These measurements cover Studio requests only.

Rebuild the Studio host from source to pick up the change. Existing registrations need no edits. The database NuGet packages do not include Studio.

## Upgrading from preview.22

From .22 to .23, existing records need no format conversion. Code that assigns record identity needs review. Protected TCP peers must move together. Back up first, settle pending writes, deploy matching packages and verify a reopen.

[Identity changes](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/envelope-revisions.md) · [TCP protection](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/tcp-record-access.md) · [Release checks](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview23-validation.md)

## Choose a preview

| Version | Channel | Focus |
| --- | --- | --- |
| [Preview.25](#preview25) | NuGet · 20 packages | Tracked edits, indexed queries, paging, analytics and write options |
| [Preview.24](#preview24) | NuGet · 18 packages | Read exact IDs in order and trace TCP operations |
| [Preview.23](#preview23) | NuGet · 18 packages | Filter before transferring records |
| [Preview.22](#preview22) | NuGet · 18 packages | A targeted text index update |
| [Preview.21](#preview21) | NuGet · 18 packages | Memory storage and a modular .NET engine |
| [Preview.20](#preview20) | NuGet · 10 packages | Private, family and shared stores |
| [Preview.19](#preview19) | NuGet · 10 packages | Link independent local repositories |
| [Preview.18](#preview18) | NuGet · 10 packages | A client can discover an approved schema |
| [Preview.17](#preview17) | NuGet · 9 packages | Atlas, offline sync and migrations join the MIT packages |
| [Preview.16](#preview16) | NuGet · 4 packages | Imports stop looking like new user activity |
| [Preview.15](#preview15) | NuGet · 4 packages | Encrypted edits survive saves and moves |
| [Preview.14](#preview14) | NuGet · 4 packages | Password accounts and clearer reconnects |
| [Preview.13](#preview13) | NuGet · 4 packages | The host decides which records a login can see |
| [Preview.12](#preview12) | NuGet · 4 packages | Readers see the last committed object |
| [Preview.11](#preview11) | NuGet · 4 packages | An online repository over TLS |
| [Preview.10](#preview10) | NuGet · 2 packages | A safe first query after subscribing |
| [Preview.9](#preview9) | Source milestone | Encryption gains record identity |
| [Preview.8](#preview8) | NuGet · 2 packages | A documentation release |
| [Preview.7](#preview7) | NuGet · 2 packages | Stale edits are rejected |
| [Preview.6](#preview6) | NuGet · 2 packages | Ordered batches and metadata on records |
| [Preview.5](#preview5) | NuGet · 2 packages | Opening a store becomes repeatable |
| [Preview.4](#preview4) | NuGet · 2 packages | Safer mobile startup and shutdown |
| [Preview.3](#preview3) | NuGet · 2 packages | File and SegmentCore reach NuGet |
| [Preview.2](#preview2) | Local test builds | A retained upgrade test, with several builds |
| [Preview.1](#preview1) | GitHub prerelease | One interface, several concrete types |

## Preview.24

**Read exact IDs in order and trace TCP operations** · NuGet · 18 packages

[Record batches](record-batches-and-tcp-tracing.md) keep duplicates and missing slots in their original positions.
Eligible shared stores can opt into concurrent replacements on different keys.
[Provider transfers](storage-migration-admission.md) can keep admitted records writable.
Atlas preserves damaged complete records and reports the failure on recovery.

**Upgrade** Rebuild with `IStoredContract<T>`, verify data formats, synchronize pending work and upgrade TCP clients and hosts together.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.24) · [Release guide](preview24-release-notes.md) · [Verification](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview24-validation.md)

## Preview.23

**Filter before transferring records** · 24 Dec 2026 · NuGet · 18 packages

A configured host can use indexes to narrow a search before returning permitted records. Each operation still checks access.

**What changed** Adds authenticated connection reuse, optional connection login, bounded batch reads, reusable indexes for eligible stable projections and optional encrypted host checkpoints. Memory stores can batch delivery to compatible backing stores.

**Corrections** Windows SegmentCore recovery retries transient sharing failures and rechecks file length. Default sync checkpoints belong to each service provider. Protected updates and deletes verify a proof bound to the caller and record.

**Compatibility** Six writable API members are restricted. Protected record protocol v2 rejects v1. This affects protected record access. Opaque connections keep their format. Existing .22 data files need no conversion.

**What to do** Update packages and rebuild. Sync pending edits before upgrading protected peers together. Keep the host signing key secure or reload after restart. Save the object returned by the repository and keep its new revision.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.23) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview23-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.22...v1.0.0-preview.23) · [Verification](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview23-validation.md) · [Sync tests](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/tests/InterfaceDB.Repositories.Tests/ResilientRepositoryTests.cs) · [Choose another preview](#choose-a-preview)

## Preview.22

**A targeted text index update** · 21 Dec 2026 · NuGet · 18 packages

The managed core updates RadixForge to 1.2.0 for prefix, suffix and substring indexes.

**What changed** The dependency can reuse parts of an index during compaction. InterfaceDB keeps the same threshold and synchronous compaction behavior.

**Corrections** No distinct InterfaceDB runtime fix was identified. The two changed C# files are tests. The compatibility comparison found no public API differences.

**Compatibility** No store, wire, permission or durability change from .21. The dependency update does not establish a general performance gain.

**What to do** Update matching packages, check dependency pins and rebuild. No data migration is required from .21. Measure the effect on the relevant text workload.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.22) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview22-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.21...v1.0.0-preview.22) · [Validation](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview22-validation.md) · [Choose another preview](#choose-a-preview)

## Preview.21

**Memory storage and a modular .NET engine** · 21 Dec 2026 · NuGet · 18 packages

Use a memory repository, choose write-through or write-behind and inject change handlers. The Studio viewer is available separately from source.

**What changed** Memory repositories offer write-through or write-behind. ICache, IGroup, injectable notifications and routing arrive. Protected TCP can return only approved fields, ID and revision. Studio is available from source.

**Corrections** Addressed Windows File replacement with overlapping readers, fallback when a custom index declines a query, and confusion between restore timeouts and caller cancellation. External handles can still block replacement.

**Compatibility** Atlas stops pulling in SegmentCore automatically. A lone main DLL is insufficient. Memory-only contents disappear on restart and in-memory write-behind can lose edits awaiting persistence.

**What to do** Reference each provider you use, restore and publish all dependencies. The split needs no file conversion. The runtime is managed .NET 10. Rust is a future direction with no release date.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.21) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview21-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.20...v1.0.0-preview.21) · [Checks](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/engine-modules-validation.md) · [Report API](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.21/Idb.Libraries/Abstraction/Services/Reporting/IGroup.cs) · [Cache API](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.21/Idb.Libraries/Abstraction/Services/Cache/ICache.cs) · [Choose another preview](#choose-a-preview)

## Preview.20

**Private, family and shared stores** · 14 Dec 2026 · NuGet · 10 packages

An application can declare who shares a dataset on its storage interface and scope the device cache to the signed-in account.

**What changed** StorageAccess adds User, Membership and Shared with host enforcement. Optional dataset keys, resumable key migration, legacy conversion and a separate trusted record of expected data support recovery.

**Corrections** The file rollback check rejects a replaced parent directory and permits concurrent verification reads. Backup and restore validate transfer paths more strictly. Keep verification state independent of the store.

**Compatibility** Explicit Shared starts separately from legacy unrestricted data. New caches do not adopt old directories. Older readers cannot open newly scoped ciphertext. Key migration runs only when requested.

**What to do** Reconcile pending edits first. Upgrade the host, then migrate the remote dataset once and every activated cache separately if enabling scoped keys. Keep old keys through verification.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.20) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview20-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.19...v1.0.0-preview.20) · [Checks](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/security-validation-20261214.md) · [Legacy guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.20/documentation/security-maintenance.md) · [Choose another preview](#choose-a-preview)

## Preview.19

**Link independent local repositories** · 14 Dec 2026 · NuGet · 10 packages

Find orders with a matching customer, or return each pair, while each repository keeps its own data and revisions.

**What changed** StorageRelationship or explicit dependency injection describes a link. JoinAsync returns pairs and WhereRelatedAsync returns qualifying source objects once. The planner can reuse exact indexes.

**Corrections** Fixed null and derived-type searches, detached encrypted reads and remote-first filtering. TCP checks batch limits including the revision clock before writing. Password work and segment read handles are bounded.

**Compatibility** Links cover direct local stores with compatible access rules. They do not introduce cascading writes, remote joins or cross-store transactions. Native account claims and relay identities have stricter validation.

**What to do** Review reserved claims, Protobuf limits and read-handle budgets. Windows peer File replacement failures also reproduced on .18. See .21 for the reader-overlap correction.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.19) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview19-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.18...v1.0.0-preview.19) · [Fix list](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/review-followup-20261212.md) · [Choose another preview](#choose-a-preview)

## Preview.18

**A client can discover an approved schema** · 4 Nov 2026 · NuGet · 10 packages

After authorization, an application can inspect the published contract without opening a record.

**What changed** The host can expose contract descriptions per alias. The optional Protobuf package includes a schema and supports revision-aware envelope serialization.

**Corrections** Managed setups are checked again after opening the version subscription. This closes a gap if the host changes the contract while the client is connecting.

**Compatibility** MessagePack remains the default. A Protobuf serializer does not add a gRPC server. Built-in contract upgrade engines expect MessagePack. The original “final feature preview” forecast was superseded.

**What to do** Use Protobuf on new data or verify an explicit conversion before changing serializer. Enable discovery only for approved aliases. Keep peers aligned.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.18) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview18-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.17...v1.0.0-preview.18) · [Serializer](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/protobuf-serialization.md) · [Setup tests](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.18/tests/InterfaceDB.Transport.Repositories.Tests/ManagedSetupTests.cs) · [Choose another preview](#choose-a-preview)

## Preview.17

**Atlas, offline sync and migrations join the MIT packages** · 4 Nov 2026 · NuGet · 9 packages

Five more packages let applications choose partitioned storage, work offline, replicate peers, merge edits and move existing data.

**What changed** Atlas, local-first and remote-first sync, peer relay, conflict resolution and two TCP adapters bring the total to nine. Provider migration supports restart and optional partial recovery.

**Corrections** An explicit storage move accepts the same nonnumeric label on both sides when no version ceilings apply. Ordered version changes still require numeric versions. Interrupted moves can resume.

**Compatibility** The original four packages were already MIT. Commercial and AtlasCore names remain for compatibility. The older revision generator adapter is marked obsolete and still ships. Let the provider assign revisions.

**What to do** Remove superseded references. Select a migration explicitly and preserve its source, receipt and clock. Installing a package alone leaves data in place.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.17) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview17-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.16...v1.0.0-preview.17) · [Storage moves](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/storage-migration.md) · [Obsolete adapter](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.17/src/InterfaceDB.Repositories/MonotonicRevisionTimestampGenerator.cs) · [Choose another preview](#choose-a-preview)

## Preview.16

**Imports stop looking like new user activity** · 4 Nov 2026 · NuGet · 4 packages

Provider authors can import committed records without sending application subscribers a second creation event.

**What changed** New provider interfaces support silent committed imports, stable integrity bytes, a fresh inventory and checks on whether synchronization can proceed.

**Corrections** File reads handle a record disappearing between lookup and open. Exclusive leases are tested before reclaim. A live lease survives even if it looks old. Ordinary saves and index maintenance continue.

**Compatibility** Writes and migration fail safely when filesystem exclusion cannot be established. Import suppression is per operation. A normal save still sends its configured notifications.

**What to do** Check locking on the actual filesystem. The public provider-to-provider migration implementation arrives in .17. No store conversion is needed just to move from .15 to .16.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.16) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview16-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.15...v1.0.0-preview.16) · [Validation](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview16-validation.md) · [Choose another preview](#choose-a-preview)

## Preview.15

**Encrypted edits survive saves and moves** · 31 Oct 2026 · NuGet · 4 packages

Field encryption now binds a value to the intended record and field. The TCP host assigns revisions.

**What changed** Remote writers request a revision range. The host commits the clock with the records. A separate policy permits trusted imports that preserve revisions.

**Corrections** Fixed encrypted values and explicit nulls, proxy reads and multi-step migrations. Direct deletes honor write policies. Corrected string ordering, checkpoint races, late writes after deletion, login admission and shared JWT refresh cancellation.

**Compatibility** Older readers cannot open the new encrypted fields even though the outer envelope stays IDB6. Ordinary clients lose direct clock control. Remote revision imports default to denied.

**What to do** Pause writes during the coordinated host and writer upgrade. Make readers compatible before switching field writes. Use legacy settings only for the controlled transition and verify rewritten data.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.15) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview15-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.14...v1.0.0-preview.15) · [Security guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/security.md) · [Choose another preview](#choose-a-preview)

## Preview.14

**Password accounts and clearer reconnects** · 30 Oct 2026 · NuGet · 4 packages

A host can offer native database accounts. A temporary identity-service outage can recover without restarting the app.

**What changed** Optional single-account and multi-account authentication join JWT. The connector records bounded failure reasons and spaces out retries when a host is busy.

**Corrections** Subscriptions can renew at known token expiry. Temporary token network failures and timeouts can retry. Rejected credentials or invalid certificates still stop access.

**Compatibility** JWT remains available. Native accounts require explicit host configuration and an account creation policy. There is no general connection pool, automatic replay of uncertain writes or cure for third-party gateway timeouts.

**What to do** Choose the login method separately from data permissions. Configure credential protection and account creation. Supply renewable credentials for long-running subscriptions.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.14) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview14-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.13...v1.0.0-preview.14) · [Connection guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/tcp-connection-reliability.md) · [Choose another preview](#choose-a-preview)

## Preview.13

**The host decides which records a login can see** · 28 Oct 2026 · NuGet · 4 packages

One hosted store can separate users, tenants or groups across keys, pages, changes and notifications.

**What changed** IDataAccessPolicy selects an authorized partition. Contract-level ownership checks can reject a whole batch before writing. Bounded partition indexes speed scoped pages.

**Corrections** Unrestricted enumeration now excludes partitioned records. A proven rejection keeps other tenants’ indexes and the session usable. An empty disconnect during setup can recover.

**Compatibility** Wire version 3 rejects earlier peers. The old TCP access mode, host switch, registration property and subject/shared flags give way to server policies. Client cache identities change.

**What to do** Upgrade both peers. Map the old policy explicitly and reconcile pending edits before replacing a cache. Unrestricted access means unpartitioned data. It carries no automatic administrator grant.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.13) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview13-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.12...v1.0.0-preview.13) · [Policy tests](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/policy-paging-review-20261028.md) · [Choose another preview](#choose-a-preview)

## Preview.12

**Readers see the last committed object** · 21 Oct 2026 · NuGet · 4 packages

Editing one returned object no longer changes another reader’s view or a cached search before a successful save.

**What changed** File and SegmentCore isolate committed copies, including nested data in strong and weak caches. Query plans report scan fallback. Logging, metrics and tracing are available.

**Corrections** Corrected numeric index comparisons and keys such as order-6. Index failures fall back to scans. Streaming no longer holds a compaction reservation across application code. File publication respects restricted parent folders.

**Compatibility** Shared-reference reads ended on the built-in providers. QueryAsync declares a possible null. A raw SegmentCore scan keeps its starting keys but can see later edits or omit intervening deletes. Old misassigned keys need an audit.

**What to do** Call SaveAsync to publish edits. Review old digit-suffixed keys. Reopen to rebuild a failed index. Test custom cache implementations separately.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.12) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview12-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.11...v1.0.0-preview.12) · [Correctness](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/storage-correctness-upgrade.md) · [Follow-up](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.12/documentation/review-followup-20261020.md) · [Choose another preview](#choose-a-preview)

## Preview.11

**An online repository over TLS** · 12 Oct 2026 · NuGet · 4 packages

An application can use the repository interface against a hosted database with authentication and change notifications.

**What changed** Two new packages add the TCP client and host, JWT validation and token providers. The connector supports revisions, atomic batches, change cursors and disposable subscriptions.

**Corrections** TCP acknowledgements reuse already decoded metadata. Storage and TCP can share the configured object serializer and preserve encryption context. Protocol framing remains separate.

**Compatibility** This connector needs a live connection. It creates no durable local replica or offline write queue. Embedded applications still run without these two packages.

**What to do** Align the client and host. Treat event delivery as a reason to refresh. Use the composition packages introduced in .17 when offline edits must survive.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.11) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview11-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.10...v1.0.0-preview.11) · [Tagged note](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.11/documentation/preview11-release-notes.md) · [Choose another preview](#choose-a-preview)

## Preview.10

**A safe first query after subscribing** · 12 Oct 2026 · NuGet · 2 packages

An application can wait for subscription registration before loading its first result set.

**What changed** Ready lets subscribers wait for previously admitted writes. RunningVersion reports the active contract version, and providers can supply revision clocks. This is the first public release with the .9 changes.

**Corrections** SegmentCore restores encrypted fields before conversion, checks the source contract version and preserves values or intentional nulls changed by later steps.

**Compatibility** Several registration and constructor signatures changed. Custom subscriptions now need Ready. The new Remote marker alone does not provide a TCP client. Older encrypted stores face the .9 reader restrictions.

**What to do** From .8, review enrolled types, encrypted payloads and backup paths. Rebuild extensions, await Ready before the initial query and verify the entire migration target before switching.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.10) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview10-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.8...v1.0.0-preview.10) · [Ciphertext](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview9-release-notes.md) · [Choose another preview](#choose-a-preview)

## Preview.9

**Encryption gains record identity** · 30 Sep 2026 · Source milestone

This source change ties encrypted records to their intended storage location. NuGet users received it in .10.

**What changed** IDBE v3 authenticates the provider, repository, contract and physical key together. Stored types are enrolled before use. The default stored-object limit is 256 MiB.

**Corrections** Encrypted fields are excluded from broad index declarations. Explicit indexes on those fields are rejected. Encrypted SegmentCore stores stop saving readable index catalogs. Backup and restore validate paths and sizes more strictly.

**Compatibility** Context-free encrypted records and old typeless MessagePack data lose default acceptance. Plain IDB6 stays readable with enrolled types. No .9 package or public .9 tag was found.

**What to do** Use the .10 guide. Keep old keys and work on a trusted copy. Legacy encryption needs a controlled rewrite. Typeless records require a separate offline conversion.

[Source change](https://github.com/ToolMaker/InterfaceDB/commit/d75938ef249eac46e0182dc0ba55f7f785743614) · [Security guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview9-release-notes.md) · [Shipped in .10](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview10-release-notes.md) · [Choose another preview](#choose-a-preview)

## Preview.8

**A documentation release** · 6 Sep 2026 · NuGet · 2 packages

The NuGet pages gained examples for revisions, notifications, retained editing and maintenance.

**What changed** The main package README grew from 24 to 170 lines. The provider README explains cleanup, operation budgets, atomic batches and compatibility.

**Corrections** This corrected missing guidance. The .7 to .8 source comparison shows no C# changes and the package comparison found no public API changes.

**Compatibility** The .7 data format, stale-write checks and opt-in engine upgrade all remain in force. No new engine fix was shipped here.

**What to do** From .7, there is no new conversion. From .6 or earlier, follow the .7 format and rollback instructions.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.8) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview8-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.7...v1.0.0-preview.8) · [Choose another preview](#choose-a-preview)

## Preview.7

**Stale edits are rejected** · 6 Sep 2026 · NuGet · 2 packages

If two people edit the same saved version, the later writer can detect a conflict.

**What changed** Revision-checked saves and deletes, optional disposable change subscriptions, retained originals for editing and configurable cleanup arrived together.

**Corrections** The provider checks revisions and publishes the new value under the same write guard. A stale save or delete can no longer silently win under the default policy.

**Compatibility** IDB6 replaces IDB5 for writes. Metadata writes without a condition are insert-only. Older readers cannot read IDB6. Optional independent-file compaction upgrades the SegmentCore manifest to 1.1 in one direction.

**What to do** Stop old writers, back up the full store and revision clock, and rebuild providers. Use the latest saved record. Subscriptions are bounded hints and can require a fresh query.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.7) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview7-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.6...v1.0.0-preview.7) · [Choose another preview](#choose-a-preview)

## Preview.6

**Ordered batches and metadata on records** · 5 Sep 2026 · NuGet · 2 packages

Batch lookups preserve input order, including repeated and missing keys. Writers can report durability explicitly.

**What changed** Bounded object loading, reusable File write coordination and lower-allocation SegmentCore journal paths reduce repeated work. Envelopes can carry up to 64 KiB of application metadata.

**Corrections** Detached metadata updates validate identity. Failed checkpoint capture preserves concurrent changes. Index maintenance targets changed fields and reusable plans see current input values.

**Compatibility** New writes use IDB5. Readers accept IDB2 through IDB5, but .5 cannot read IDB5. Custom envelopes must supply ExtensionMetadata. A repository constructor changed.

**What to do** Rebuild custom integrations. Keep a verified pre-upgrade backup for rollback. Field encryption alone does not cover extension metadata.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.6) · [Release guide](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview6-release-notes.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.5...v1.0.0-preview.6) · [Choose another preview](#choose-a-preview)

## Preview.5

**Opening a store becomes repeatable** · 2 Sep 2026 · NuGet · 2 packages

Repeated startup can reuse the repository without rebuilding the same index or duplicating work.

**What changed** Initialization coordinates concurrent callers. SegmentCore records the routing algorithm and seed, and backup and restore preserve them. External changes account for revisions.

**Corrections** Loading the initial objects no longer replaces a concurrent update or brings back a deleted record. Failure during shutdown releases the writer lease.

**Compatibility** Reopening with a different routing identity now fails before keys can be routed to the wrong stripe.

**What to do** Keep the existing hash configuration with the store. Verify data and routing when testing a restore.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.5) · [SegmentCore](https://www.nuget.org/packages/InterfaceDB.Storage.SegmentCore/1.0.0-preview.5) · [Source README](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.5/README.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.4...v1.0.0-preview.5) · [Choose another preview](#choose-a-preview)

## Preview.4

**Safer mobile startup and shutdown** · 1 Sep 2026 · NuGet · 2 packages

Android and Apple applications gained storage safeguards for their different filesystem APIs.

**What changed** Added asynchronous index disposal, Android writer exclusion and durable directory publication, plus Apple-compatible leases.

**Corrections** The File provider avoids the unsupported iOS file watcher. Mac Catalyst retains its own supported watcher path.

**Compatibility** iOS callers cannot rely on external file watching to detect changes. The provider keeps its in-process behavior. The mobile checks do not qualify every device or filesystem.

**What to do** Dispose the provider asynchronously and test storage, restart and change delivery on the target device.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.4) · [SegmentCore](https://www.nuget.org/packages/InterfaceDB.Storage.SegmentCore/1.0.0-preview.4) · [Source README](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.4/README.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.3...v1.0.0-preview.4) · [Choose another preview](#choose-a-preview)

## Preview.3

**File and SegmentCore reach NuGet** · 26 Aug 2026 · NuGet · 2 packages

Choose simple files or an append-only log while application code stays on one repository contract.

**What changed** The first two MIT packages ship storage through versioned interfaces, MessagePack, versioning, encryption and indexes. SegmentCore adds atomic batches within one store, log recovery, checkpoints, compaction, saved index catalogs and backup and restore.

**Corrections** The cache drops obsolete group membership when a record changes group. Tests also cover incomplete log tails, uncommitted transactions and rebuilding stale or corrupt derived indexes.

**Compatibility** SegmentCore adds a choice. File remains available. One process owns a live SegmentCore root and transactions cover a single store.

**What to do** Pick the provider explicitly. An application can run embedded with no remote service.

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.3) · [SegmentCore](https://www.nuget.org/packages/InterfaceDB.Storage.SegmentCore/1.0.0-preview.3) · [Source README](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.3/README.md) · [Code changes](https://github.com/ToolMaker/InterfaceDB/compare/v1.0.0-preview.1...v1.0.0-preview.3) · [Provider guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.3/documentation/segment-core-storage-provider.md) · [Cache tests](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.3/InterfaceDb.Tests/EnvelopeConcurrentDictionaryTests.cs) · [Choose another preview](#choose-a-preview)

## Preview.2

**A retained upgrade test, with several builds** · Undated · Local test builds

Local copies show File and SegmentCore being tested together before public packaging.

**What changed** The upgrade script uses .2 to create an older SegmentCore store. Local package pairs carry the main library and the append-only provider.

**Corrections** There is no unique public change list. The retained builds differ, even though the API comparison found no public surface difference between the local pairs checked.

**Compatibility** There is no matching public tag or NuGet entry. The exact contents of a particular .2 build depend on the archive.

**What to do** If you have a .2 store, keep the original package files and test a copy. A version string alone cannot identify the build.

[Upgrade fixture](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/Scripts/Test-SegmentCorePackageUpgrade.ps1) · [Recorded use](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.3/documentation/segment-core-storage-provider.md) · [NuGet list](https://api.nuget.org/v3-flatcontainer/interfacedb/index.json) · [Choose another preview](#choose-a-preview)

## Preview.1

**One interface, several concrete types** · 23 Aug 2026 · GitHub prerelease

The first public GitHub preview stored one file per object through a typed repository.

**What changed** Versioned contracts, multiple implementations, migrations, caching and optional record or field encryption were already present. Property indexes covered exact, range, prefix, suffix and literal substring searches.

**Corrections** The tagged change corrected a Release configuration integration test. Earlier storage work included recovery of abandoned writes. This is the source baseline.

**Compatibility** The public tag has File storage. Local builds bearing the same number also contain SegmentCore, so their contents cannot be attributed to that public tag.

**What to do** Use this release as design history. The first listed NuGet packages are .3.

[GitHub release](https://github.com/ToolMaker/InterfaceDB/releases/tag/v1.0.0-preview.1) · [Tagged README](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.1/README.md) · [Choose another preview](#choose-a-preview)

## Check your upgrade

| Area | Previews | Action |
| --- | --- | --- |
| Existing files | .6 and .7 | Preserve complete pre-upgrade data and clocks. Do not point older writers at IDB5 or IDB6. SegmentCore manifest 1.1 is a distinct, optional transition. |
| Encryption | .10, .15 and .20 | Separate three tasks. Whole-record protection changed in .10, individual fields in .15, and per-dataset keys are optional in .20. Retain old keys, verify copies and prevent incompatible writers from returning. |
| Reads and keys | .12 | Save edits explicitly. Audit records with logical keys ending in digits if older builds were used. Correcting the lookup cannot recreate a lost key. |
| Remote access | .13, .15 and .23 | Review policy selection, host-owned revisions and protected record protocol v2. Drain pending changes and test both ends. Client compatibility depends on the mode. |
| Storage moves | .17, .18 and .20 | Provider migration, serializer conversion and key migration are different operations. A package upgrade performs none of them automatically. |
| Deployment | .21 to .23 | Restore the entire dependency graph and reference both providers if you use both. Update all direct references together. Reopen a copy and verify reads, conflicts, events, permissions and restart. |

From .22 to .23, existing records need no format conversion. Code that assigns record identity needs review. Protected TCP peers must move together. Back up first, settle pending writes, deploy matching packages and verify a reopen.

[Earlier guides](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/README.md#earlier-releases) · [All tags](https://github.com/ToolMaker/InterfaceDB/tags) · [NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.23)
