# InterfaceDB

**[InterfaceDB 1.0.0-preview.23 on NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.23)**
· [Upgrade guide](documentation/preview23-release-notes.md)
· [Release verification](documentation/preview23-validation.md)
· [Core and storage modules](documentation/engine-modules.md)

> **Project direction.** Preview.23 runs on managed .NET 10. We plan to move engine development to Rust.
> Long-term support for this C# repository is undecided. No retirement date has been set.

**Using protected TCP records?** Upgrade clients and hosts together. Protected protocol v2 binds an edit to the authenticated caller, data scope, record ID and revision. Rebuild custom providers for the [read-only envelope identity](documentation/envelope-revisions.md#using-the-read-only-identity).

[Choose indexes per property](documentation/indexes.md) and run eligible searches on the [TCP host](documentation/tcp-repository.md#server-side-search). Active indexes live in memory. Choose whether to [save a restart copy](documentation/local-search-indexes.md) independently of record storage. Preview.23 also adds reusable authenticated connections, bounded batch reads and [Memory repository options](documentation/memory-repository.md).

Preview.22 updates the indexing dependency to RadixForge 1.2.0. Upgrade all InterfaceDB packages
together and rebuild. No data migration is required from preview.21.
The [benchmark report](documentation/radixforge-sql-20261221.md) covers large indexed
updates, smaller insert batches and full-object reads alongside SQLite and SQL Server.

[Preview.21](documentation/preview21-release-notes.md) separated the engine and storage libraries while keeping `IRepository<TContract>`.
Restore all packages together and republish your app. If you use both Atlas and SegmentCore,
reference both providers explicitly. The split requires no data migration.

Preview.21 added [Memory repositories](documentation/memory-repository.md),
[injectable notifications](documentation/repository-notifications.md#inject-a-local-handler),
[host-controlled TCP record access](documentation/tcp-record-access.md) and
[optional network managers](documentation/network-managers.md).

[Preview.20](documentation/preview20-release-notes.md) introduced account and dataset boundaries.
Choose [user, membership or shared access](documentation/repository-access.md)
for a remote repository. Managed devices keep each account's data and pending
edits separate. Optional [scoped encryption](documentation/scoped-encryption.md)
and [rollback protection](documentation/security-maintenance.md) have explicit
upgrade steps for existing stores.

Preview.19 added indexed joins and existence queries across independent local repositories.
See the [release and upgrade notes](documentation/preview19-release-notes.md),
[relationship guide](documentation/relationships.md) and
[publication verification](documentation/preview19-validation.md).

Preview.18 introduced TCP contract discovery and an optional Protobuf package.
See the [release and upgrade notes](documentation/preview18-release-notes.md)
and [publication verification](documentation/preview18-validation.md).

Preview.17 made every implemented module available under MIT,
including Atlas, local/remote and peer repositories, storage migration and conflict resolution.
That release shipped nine coordinated packages. See the [package map and upgrade notes](documentation/preview17-release-notes.md)
and [verification/publication status](documentation/preview17-validation.md).

Preview.18 includes an optional [Protobuf serializer for gRPC integrations](documentation/protobuf-serialization.md),
with [MessagePack, TCP and SQL benchmark results](documentation/performance-protobuf-sql-20261104.md).
MessagePack remains the default serializer.

If InterfaceDB helps you or your business, please consider [sponsoring maintenance](SPONSORING.md).
Sponsorship is optional and adds no conditions to the [MIT license](LICENSE).

InterfaceDB is an interface-first object repository and embedded object database for .NET 10. Application code works with versioned interfaces and `IRepository<TContract>`; serialization, concrete types, storage providers, indexes, migrations, caching, concurrency, and encryption stay behind that boundary.

The central design rule is simple:

> Let the application core depend on contracts and repository abstractions, not storage implementations.

InterfaceDB is not an ORM. An ORM maps objects to a relational model. InterfaceDB persists polymorphic object implementations behind interface contracts and provides the repository, envelope, migration, index, and storage lifecycle itself.

## InterfaceDB Studio

[Run the MAUI Blazor Hybrid app or embed its Razor components](documentation/studio.md).
Design shows the storage interfaces, their implementations, attributes and links.
Data lets an authorized user inspect approved fields in their existing scope.
Each eligible interface card offers an optional [page cache and reporting group](documentation/cache-and-groups.md).
Reports can cache just their totals without filling the application's object cache.
Studio is available from source. Its four linked repositories include a shopping cart
stored entirely in memory. Select `ICartItem` to see the storage and write policy.

## Why Use It?

- Keep file I/O, serialization, and storage locations out of domain and application services.
- Store several concrete implementations behind one interface.
- Change the storage provider below `IRepository<TContract>` without changing callers.
- Version contracts and migrate stored objects deliberately.
- Add exact, range, prefix, suffix, and ordinal contains indexes with attributes.
- [Join two independent local repositories](documentation/relationships.md) using named keys and typed C# queries in preview.19.
- Choose metadata-only, weak, or strong object caching per workload.
- Use authenticated AES-GCM encryption, field-level encryption, and key rotation when configured.
- Run locally without a database server or connection string.
- Choose independent inspectable files, append-only SegmentCore or prefix-partitioned Atlas storage.
- Use a [Memory repository](documentation/memory-repository.md) on its own or with one or more local backing stores.

InterfaceDB fits desktop applications, local-first tools, embedded application data and offline workloads. One application can use multiple stores. A single repository can hold many objects and concrete implementations. A named relationship can match objects across repositories while each store keeps its own data, revisions and lifecycle.

For distributed transactions, arbitrary SQL queries or a persistent full-text/vector engine, see [Product Positioning](documentation/product-positioning.md).

## Optional online TCP access

The MIT `InterfaceDB.Transport` connector uses `IRepository<T>` against one remote database,
with TLS, configured authentication and disposable pub/sub refresh hints. It creates no persistent client database
and has no offline fallback or queued writes. The server owns its database files.
`InterfaceDB.Authentication` provides the optional JWT/OIDC services; embedded users need neither package.
Basic online access is independent of optional local/remote composition and peer relay packages. See the [local/remote guide](documentation/local-remote-repositories.md), [managed setups](documentation/server-managed-setups.md) and [peer replication](documentation/peer-replicated-repository.md).
See [online TCP integration](documentation/tcp-repository.md) and [hosting](documentation/tcp-transport.md).

The authentication package also offers [native database username/password authentication](documentation/native-account-authentication.md),
with single/multiple accounts, encrypted credential storage and explicit account-creation/data policies.
This is opt-in; existing JWT and certificate configurations retain their behavior.

## The Programming Model

```powershell
dotnet add package InterfaceDB --version 1.0.0-preview.23
# Add the optional append-only provider when required
dotnet add package InterfaceDB.Storage.SegmentCore --version 1.0.0-preview.23
```

> Preview compatibility: APIs and storage formats may still change before stable `1.0.0`.
> Preview.9 keeps plaintext envelopes at `IDB6` and changes AES-GCM writes to context-bound `IDBE`
> version 3. Older contextless encrypted frames require an explicit migration window and complete
> rewrite before strict mode is restored. See the [preview.9 release notes](documentation/preview9-release-notes.md).

Define a versioned interface in the application contract layer:

```csharp
using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;

[StorageScope(VersionTag = "1.0.0")]
public interface IPerson : IStoredContract<IPerson>
{
    [SearchIndex]
    string Name { get; set; }

    [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.Range)]
    int Age { get; set; }

    [SearchIndex]
    string Role { get; set; }
}
```

### One Repository, Multiple Concrete Types

Implement the same interface more than once. These are ordinary application classes; none inherits an InterfaceDB persistence base class:

```csharp
using Idb.Libraries.Abstractions.Services.Serialization;

public sealed class Student : IPerson
{
    public string Name { get; set; } = string.Empty;
    public int Age { get; set; }
    public string Role { get; set; } = "Student";
    public string Course { get; set; } = string.Empty;
    public IObjectEnvelope<IPerson>? Envelope { get; private set; }
}

public sealed class Employee : IPerson
{
    public string Name { get; set; } = string.Empty;
    public int Age { get; set; }
    public string Role { get; set; } = "Employee";
    public string Department { get; set; } = string.Empty;
    public IObjectEnvelope<IPerson>? Envelope { get; private set; }
}

public sealed class SeniorCitizen : IPerson
{
    public string Name { get; set; } = string.Empty;
    public int Age { get; set; }
    public string Role { get; set; } = "SeniorCitizen";
    public string DiscountCardNumber { get; set; } = string.Empty;
    public IObjectEnvelope<IPerson>? Envelope { get; private set; }
}
```

`IRepository<IPerson>` is one mixed, polymorphic repository. It can store all three classes together. InterfaceDB records each object's concrete type and restores that exact runtime type later when it is enrolled in the repository's runtime-type allowlist, including properties such as `Course`, `Department`, and `DiscountCardNumber` that are not part of `IPerson`.

At the composition root, register the file provider and resolve the repository abstraction:

```csharp
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Implementation.Extensions;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddRepository<IPerson>(new PersonOptions());

await using var provider = services.BuildServiceProvider();
var people = provider.GetRequiredService<IRepository<IPerson>>();

await people.InitializeAsync();
await people.SaveManyAsync(new IPerson[]
{
    new Student { Name = "Jane", Age = 22, Course = "Physics" },
    new Employee { Name = "John", Age = 41, Department = "Engineering" },
    new SeniorCitizen { Name = "Mary", Age = 72, DiscountCardNumber = "SC-1042" }
});

// Read the mixed collection through the common contract.
await foreach (var person in people.QueryManyAsync(_ => true))
{
    Console.WriteLine($"{person.GetType().Name}: {person.Name}");
}

// Or request only one concrete implementation.
await foreach (var employee in people.QueryManyAsync<Employee>(
    employee => employee.Department == "Engineering"))
{
    Console.WriteLine(employee.Name);
}

await foreach (var person in people.SearchManyAsync(
    person => person.Age >= 18 &&
              person.Name.StartsWith("Ja", StringComparison.Ordinal)))
{
    Console.WriteLine(person.Name);
}
```

The application service sees `IPerson` and `IRepository<IPerson>`. Only the composition root selects the file-backed implementation. See [Storing Multiple Concrete Types](documentation/polymorphic-storage.md) for the full polymorphic model.

See [Getting Started](documentation/getting-started.md) for the complete `PersonOptions` class and query examples.

The `Age` and `Name` declarations let the expression above narrow candidates by age and ordinal prefix. For a suffix lookup, add `SearchIndexMode.Suffix` alongside the exact and prefix flags. See [Getting Started](documentation/getting-started.md) for a complete, runnable example that inspects the resulting plan.

## Query across local repositories

Register each local repository as usual. With one store per contract, this attribute on
`IOrder` automatically links an order to its customer in preview.19.

```csharp
[StorageRelationship(typeof(ICustomer), nameof(ICustomer.Id), Name = "buyer")]
int? CustomerId { get; set; }
```

For multiple stores of the same contract, or to keep the mapping in the composition root,
select the keys explicitly. A matching explicit registration takes precedence.

```csharp
services.AddRelationship<IOrder, ICustomer, int?>(
    "buyer", "orders", "customers", o => o.CustomerId, c => c.Id);
```

Either way, inject `[FromKeyedServices("buyer")] IRelationship<IOrder, ICustomer, int?> buyers`
into a scoped service to use ordinary C# join syntax.

```csharp
var openOrders = from o in buyers.Source
                 where o.IsOpen
                 join c in buyers.Target.Where(c => c.Region == "Gauteng")
                     on o.CustomerId equals (int?)c.Id
                 select new { o.Number, c.Name };
```

Enumerate the result with `await foreach`. The [relationship guide](documentation/relationships.md)
covers ownership checks, nested keys and query plans. The [runnable example](samples/InterfaceDB.Relationships/Program.cs)
keeps an invoice snapshot in SegmentCore and reads the current customer from Atlas.

## Implemented Features

- File-per-object storage in flat, versioned directories.
- Single- and multiple-object logical cardinality.
- GUID v7, sequential, and custom storage identity factories.
- Single and concurrent bulk saves, delete, existence, streaming, first, and single-result APIs.
- Polymorphic concrete type recovery.
- Exact, range, ordinal prefix, ordinal suffix, and literal ordinal contains indexes; encrypted fields are never persisted into them.
- Cost-aware `AND` intersections, safe `OR` unions, bounded ranges, residual predicates, and query-plan diagnostics.
- File change watching and in-process added/stored/removed/deleted notifications.
- Revision-checked writes and stale-write rejection, with legacy abandoned-proposal recovery.
- Performance and Durable file-write modes.
- Eager strict, eager tolerant, and lazy runtime migrations.
- MessagePack `IDB6` envelopes with exact-match revision writes and backward reads for `IDB2`–`IDB5`.
- Frozen per-contract runtime-type allowlists enforced before object construction and serialization.
- Whole-envelope and selected-field AES-GCM encryption, with context-bound `IDBE` version 3 writes.
- Active and historical key handling, compare-before-replace rotation on read, and File-provider full-store rotation.
- Windows Credential Manager key storage.
- Roslyn diagnostics that protect immutable contract baselines.
- Pluggable SegmentCore append-only storage with atomic bulk transactions, grouped WAL durability, retained-WAL seek boundaries, full/delta checkpoints, automatic paged primary locators, conditional persisted secondary-index catalogs, bounded streaming/integrity verification, provider migration, quota-controlled online backup/restore, and interruption-safe background compaction.

## Preview.11 Changes

Preview.11 adds public TCP/authentication packages and shared configurable envelope serialization. TCP metadata updates reuse the current materialized envelope; default storage and wire formats are unchanged. See the [preview.11 upgrade guide](documentation/preview11-release-notes.md).

## Preview.10 Changes

Preview.10 added subscription readiness, running contract-version reporting, provider-owned revision clocks, updated dependencies and native SegmentCore migration fixes. Encrypted properties are restored before conversion, and incorrect canonical source versions are rejected. See the [preview.10 release notes](documentation/preview10-release-notes.md) for API compatibility and upgrades from preview.8 or preview.9.

## Preview.9 Security Changes

Preview.9 adds context-bound encrypted writes, a 256 MiB default stored-object limit, default rejection of legacy non-`IDB` typeless payloads, frozen per-contract runtime-type allowlists, deterministic named encryption registration, and safeguards that keep encrypted fields out of persistent search indexes. Encrypted SegmentCore repositories now keep search indexes in memory and purge stale plaintext catalog artifacts.

SegmentCore backup and restore reject observed links and reparse points. Restore accepts only known canonical manifest paths and has configurable manifest, file-count, per-file, aggregate-byte, path-depth, duration, and free-space admission through `SegmentCoreRestoreOptions`; the default reserve is 64 MiB.

Encrypted stores from preview.8 or earlier need a controlled upgrade: retain a verified pre-upgrade backup, enable `AllowContextlessPayloadMigration`, and convert every encrypted payload as `IDBE` v3. The File provider supplies a full-store rotation operation; SegmentCore requires complete record enumeration/materialization followed by checkpoint and integrity verification. Reopen in strict mode and enumerate again before disabling the migration window. Preview.8 cannot read v3 ciphertext. The detailed [preview.9 release notes](documentation/preview9-release-notes.md) include rollback and migration guidance.

## Mobile And Apple Platforms

The `InterfaceDB` and `InterfaceDB.Storage.SegmentCore` packages can be consumed by .NET 10
Android, iOS, and Mac Catalyst applications, as well as ordinary .NET 10 macOS processes. Android
has passed a trimmed Release/Mono AOT emulator qualification covering file-provider and SegmentCore
save, checkpoint, reopen, and indexed lookup. Apple target-framework consumers compile cleanly;
final iPhone and Mac runtime durability qualification still requires a Mac with Xcode. See the
[SegmentCore platform guidance](documentation/segment-core-storage-provider.md#android-support)
before selecting a mobile data root or application-lifecycle policy.

## Current Performance Snapshot

The [24 December network comparison](documentation/tcp-comparison-20261224.md) covers native TCP, HTTPS gateways, SQL and document stores. The 200-edit test took five protocol requests for the eligible SegmentCore workload. SQL Server with Dapper still returned broad ranges faster. See the [cache tests](documentation/memory-cache-comparison-20261223.md) for process memory, Redis, Valkey and Garnet.

### Earlier comparisons

The [indexed-read comparison](documentation/indexed-reads-20261212.md) measures
SegmentCore and Atlas with both serializers against SQL Server and SQLite.
It includes direct SQL readers and Dapper, object-cache costs, File and TCP.

The [MessagePack and Protobuf study](documentation/serializer-performance-20261212.md)
compares the optimized libraries with the committed baseline using complete
objects, SQL Server and SQLite, each with direct readers and Dapper. MessagePack
had the lower standalone encoding and decoding times. Protobuf used 43% fewer
bytes per short envelope and about 13–14% less total space for the 100,000-row
log stores. SQL Server with Dapper led on broad reads at that scale with
metadata caching. See the separate retained-object results before choosing a
cache or serializer.

The [earlier 12 December 2026 comparison](documentation/performance-sql-20261212.md)
covers SegmentCore, Atlas, File, local SQL Server, SQLite and three TCP workloads.
With 10,000 records and `MetadataOnly`, SegmentCore returned 948 objects in
1.35 ms and Atlas in 1.81 ms by median. SQL Server took 1.67 ms and direct
SQLite took 1.20 ms. SQL Server led on both broad queries in the separate
50,000-record experiment. Explicit-flush inserts on both log engines were
around 3.1 ms each, compared with 0.230 ms for SQL Server.

These are measurements on one Windows workstation with warm OS caches.
The repository runner checks count and a checksum of all six fields, then
verifies complete snapshots after reopening. The report separates object
caching, flush strategies, index coverage, grouped writes and TCP session
costs. See [Current Performance Results](documentation/performance-results.md)
and [Benchmark Methodology](documentation/production-benchmark-gate.md).

### Earlier File and storage-core measurements

On the repository's Windows/NVMe development machine, an earlier 1,000-object File quick gate measured one independent Durable write per object at a 5.574 ms median. The equivalent SQLite FULL autocommit measurements were 1.927 ms through `Microsoft.Data.Sqlite` and 1.936 ms through Dapper. The optimized file protocol is 2.74 times faster than InterfaceDB's earlier 15.299 ms Durable baseline while preserving all forced-process recovery and cross-process tests.

These are local diagnostic measurements, not universal rankings. The production-gate query paths return complete objects for every engine, verify count and checksum, and include mapping from the storage API into the object model; SQL scalar reads are not treated as equivalent to InterfaceDB object retrieval. The curated file-provider query rows use `StrongObject` and therefore describe a hot InterfaceDB object cache. `MetadataOnly`, with a fresh managed object created for every result, is the canonical mode for storage-to-object comparisons; a true cold-media claim additionally requires a controlled cold-cache run. Raw SegmentCore payload and provider-open measurements are reported separately and are not object-query results.

**SegmentCore is now integrated as a pluggable InterfaceDB provider.** It preserves `IRepository<TContract>`, encryption, polymorphism, and the existing exact/range/prefix/suffix/contains query layer while adding atomic `SaveManyAsync`, concurrent WAL group commit, mutation-WAL recovery, dirty-stripe full/delta checkpoints, no-op checkpoint reuse, retained-WAL seek acceleration, automatic paged primary locators, plaintext-repository search-index catalogs, parallel reopen, bounded streaming/integrity verification, explicit migration, admitted online backup/restore, automatic maintenance, and bounded copy-forward compaction. Encrypted repositories rebuild indexes in memory and remove persistent catalog artifacts.

Storage tuning is formalized through provider-neutral `StoragePolicy` hardware profiles
(`Portable`, `LowMemory`, `HighThroughput`, `WindowsNvme`, or `Custom`) and complete,
inspectable `SegmentCoreRepositoryOptions`. Profiles provide reproducible starting points while
explicit provider options retain control over every stripe, queue, durability, read, checkpoint,
and compaction setting.

In the latest maintained 5,000-object, five-iteration run, portable explicit-flush mutation WAL was SQLite-class and reached 166,914 records/s at batch 1,000, 1.21x SQLite before maintenance. Qualified Windows write-through reached 303,783 records/s at batch 1,000 and 4,368 independent durable writes/s, respectively 2.22x and 14.54x SQLite; it remained ahead after the symmetric maintenance checkpoint at every batch. Bounded compaction limited the longest observed exclusive slice to 14.88 ms under explicit flush and 8.79 ms under write-through. See [SegmentCore Storage Provider](documentation/segment-core-storage-provider.md) for setup, operations, results, and explicit boundaries.

A separate 10,000-object production pilot now exercises the public repository stack and every
persisted index family across five mutation cycles, checkpoint, compaction, verified backup,
reopen, restore, and catalog rebuild. It finished with 10,500 fully compared objects and no integrity
or query mismatch. SegmentCore also exposes listener-disabled-by-default `System.Diagnostics.Metrics`
for open stages, maintenance outcomes/latency, and storage sizes.

The latest one-million-record storage-core scale A/B passed in both modes. Resident locators reopened in 927.2 ms and allocated 139.9 MiB; paged locators reopened in 42.6 ms and allocated 25.2 MiB—a 21.8x reopen improvement and 82.0% allocation reduction. Paging costs more checkpoint time and about 40% sampled raw-payload point-read throughput, so the default switches automatically at 100,000 live entries. These measurements do not include repository object materialization and are local engineering measurements, not universal rankings.

SegmentCore is not presented as a general SQLite replacement: SQLite has the lower measured provider-open cost, maintenance can dominate very large batches at deliberately short checkpoint intervals, and SegmentCore does not implement SQL joins, relational constraints, multiple writer processes, or cross-store transactions. Provider-open timings stop before first-result object materialization and must not be read as end-to-end query latency. The five-minute Windows raw-store mixed soak, current 30-second/12.6-million-operation raw-store rerun, ENOSPC-equivalent recovery, all 93 Linux-container SegmentCore tests, 20 direct Linux InterfaceDB tests, 49 Linux integration scenarios, provider migration, online backup/restore, compatibility enforcement, package upgrade, and a 35.65 GB raw-payload larger-than-memory gate pass. The full virtualized-Linux strict-durability benchmark was 5.4% faster than SQLite at p50; the desired 15% lead remains an advisory optimization target, not a release blocker. Actual physical power-cut evidence remains outstanding and gates stable `1.0.0`; bare-metal Linux/NVMe and cold-media measurements are lower-priority hardware-specific characterization.

## Documentation

- [Documentation Index](documentation/README.md)
- [P2P and dynamic server networking](documentation/network-managers.md)
- [Why InterfaceDB](documentation/why-interfacedb.md)
- [Getting Started](documentation/getting-started.md)
- [Storing Multiple Concrete Types](documentation/polymorphic-storage.md)
- [Configuration](documentation/configuration.md)
- [Feature Guide](documentation/features.md)
- [Architecture](documentation/architecture.md)
- [Core and storage modules](documentation/engine-modules.md)
- [Security And Encryption](documentation/security.md)
- [User, membership and shared repositories](documentation/repository-access.md)
- [Scoped encryption and key migration](documentation/scoped-encryption.md)
- [Tenant, Group And Data Access Policies](documentation/data-access-policies.md)
- [JWT Authentication And Keycloak Configuration](documentation/jwt-authentication.md)
- [Contract Versioning And Migrations](documentation/migrations.md)
- [Storage, Indexing, And Performance](documentation/storage-indexing-performance.md)
- [Query Planning](documentation/query-planning.md)
- [Search Index Strategies](documentation/search-index-strategies.md)
- [Current Performance Results](documentation/performance-results.md)
- [Production Benchmark And Stress Gate](documentation/production-benchmark-gate.md)
- [SegmentCore Storage Provider](documentation/segment-core-storage-provider.md)
- [SegmentCore Transactions And Performance](documentation/segment-core-transactions.md)
- [Preview.10 Release Notes](documentation/preview10-release-notes.md)
- [Preview.9 Release Notes](documentation/preview9-release-notes.md)
- [Roadmap](documentation/roadmaps.md)

## Build And Verify

For everyday edits, run `pwsh -File ./Scripts/Test-Changed.ps1`. Add `-List` to
preview the affected tests or `-Watch` to rerun them as you save. See
[Local verification](CONTRIBUTING.md#local-verification) for the selection rules.
NuGet releases run the complete test inventories.

### Full local verification

Prerequisite: .NET SDK 10.0.401 or a compatible newer feature band selected by `global.json`. The contract analyzers require Roslyn 5.9; older compiler hosts can skip them with `CS9057`. They run during Debug and Release compilation and add no runtime database work.

```powershell
dotnet restore InterfaceDB.sln
dotnet build InterfaceDB.sln -c Release --no-restore -warnaserror:CS9057
./Scripts/Test-Selection.ps1
./Scripts/Test-AllSuites.ps1
dotnet run -c Release --no-build --no-restore --project InterfaceDb.IntegrationTests
dotnet run -c Release --no-build --no-restore --project StorageBenchmarks.Transactions -- --segment-core-production-pilot --quick
```

Run the example:

```powershell
dotnet run -c Release --project InterfaceDb.ConsoleApp
```

Run the canonical fresh managed object-materialization quick gate:

```powershell
.\Scripts\Test-ProductionGate.ps1 -Quick -Cache metadata
```

Generated traces, BenchmarkDotNet artifacts, test data, and gate reports are intentionally ignored. Curated, reproducible results belong in `documentation/performance-results.md`.

## Project Status

[Preview.23](documentation/preview23-release-notes.md) has 18 MIT packages. Install only the modules you need and keep their versions aligned. Review [release checks](documentation/preview23-validation.md) and [remaining platform and durability qualification](documentation/roadmaps.md#remaining-work) before deployment.

### Earlier releases

`1.0.0-preview.17` introduced nine packages under MIT, including the formerly commercial features. See the [package map](documentation/preview17-release-notes.md) and [verified publication](documentation/preview17-validation.md). Install only the modules you use, with matching versions.

`1.0.0-preview.15` was published to NuGet.org on 31 October 2026 after Windows/Linux CI. It adds reviewed storage and authentication corrections, context-bound encrypted fields and server-owned remote revisions. See [the coordinated upgrade instructions](documentation/preview15-release-notes.md) and [published-package verification](documentation/preview15-validation.md). Update all four packages and rebuild clients and hosts together.

`1.0.0-preview.14` was published to NuGet.org on 30 October 2026 after Windows/Linux CI and fresh-feed package-consumer verification. It adds connection recovery, safe diagnostics and opt-in native database accounts. See [the release notes](documentation/preview14-release-notes.md) and [verification receipt](documentation/preview14-validation.md). Rebuild clients and hosts with the matching package set.

`1.0.0-preview.13` was published to NuGet.org on 28 October 2026 after Windows/Linux CI and package-consumer verification; see [its validation record](documentation/preview13-validation.md). It adds tenant/group access policies and the reviewed isolation, paging and reconnect corrections. Update all four public packages and TCP clients/hosts together, following the [breaking upgrade notes](documentation/preview13-release-notes.md#breaking-upgrade-from-preview12). Preview.12 added reviewed storage corrections, committed-value cache isolation, serializer-context optimization and opt-in telemetry. It retained preview.11's public TCP/JWT packages and shared serializer support, the preview.10 fixes, and preview.9's runtime security hardening and `IDBE` ciphertext-format transition. Upgrades from older previews require the documented migration steps. APIs and storage formats can still change before stable 1.0.0. The [source security update after preview.19](documentation/security-maintenance.md) adds Windows and Linux transfer checks, optional local rollback detection and offline conversion. Physical power-loss evidence, isolated Windows volume exhaustion and Apple-device qualification remain outstanding. See the [preview.9 release notes](documentation/preview9-release-notes.md) for migration and rollback requirements.
