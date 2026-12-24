# InterfaceDB

InterfaceDB is an embedded object database for .NET 10. Define a versioned C# interface and use `IRepository<TContract>` to save and query its implementations. One repository can hold several concrete types. An application can link independent repositories and subscribe to changes.

[Get started](documentation/getting-started.md) · [Choose indexes](documentation/indexes.md) · [Connect over TCP](documentation/tcp-repository.md) · [Explore the documentation](documentation/README.md)

**[InterfaceDB 1.0.0-preview.23 on NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.23)**
· [Upgrade guide](documentation/preview23-release-notes.md)
· [18 verified packages](documentation/preview23-validation.md#signed-archive-hashes)
· [Core and storage modules](documentation/engine-modules.md)

Choose File, SegmentCore, Atlas or Memory through dependency injection. Your application uses the same contract across providers. InterfaceDB manages serialization, migrations, revision checks and optional encryption. MessagePack is the default. [Protobuf](documentation/protobuf-serialization.md) is available separately.

> **Project direction.** Preview.23 runs on managed .NET 10. We plan to move engine development to Rust.
> Long-term support for this C# repository is undecided. No retirement date has been set.

**Protected TCP records.** Upgrade clients and hosts together. Protected protocol v2 binds an edit to the authenticated caller, data scope, record ID and revision. Rebuild custom providers for the [read-only envelope identity](documentation/envelope-revisions.md#using-the-read-only-identity).

[Choose indexes per property](documentation/indexes.md) and run eligible searches on the [TCP host](documentation/tcp-repository.md#server-side-search). Active indexes live in memory. Choose whether to [save a restart copy](documentation/local-search-indexes.md) independently of record storage. Preview.23 also adds reusable authenticated connections, bounded batch reads and [Memory repository options](documentation/memory-repository.md).

If InterfaceDB helps you or your business, please consider [sponsoring maintenance](SPONSORING.md).
Sponsorship is optional and adds no conditions to the [MIT license](LICENSE).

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
- [Join two independent local repositories](documentation/relationships.md) using named keys and typed C# queries.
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
`InterfaceDB.Authentication` provides optional JWT/OIDC services. An embedded repository can run without either package.
Basic online access is independent of optional local/remote composition and peer relay packages. See the [local/remote guide](documentation/local-remote-repositories.md), [managed setups](documentation/server-managed-setups.md) and [peer replication](documentation/peer-replicated-repository.md).
See [online TCP integration](documentation/tcp-repository.md) and [hosting](documentation/tcp-transport.md).

The authentication package also offers [native database username/password authentication](documentation/native-account-authentication.md),
with single/multiple accounts, encrypted credential storage and explicit account-creation/data policies.
Database accounts can opt into [one login per TLS connection](documentation/native-account-authentication.md#optional-login-per-tls-connection). Existing JWT and certificate configurations retain their behavior. Review [connection reuse](documentation/tcp-repository.md#reusing-a-connection) and [host-controlled record access](documentation/tcp-record-access.md) when configuring the host.

## The Programming Model

```powershell
dotnet add package InterfaceDB --version 1.0.0-preview.23
dotnet add package Microsoft.Extensions.DependencyInjection --version 10.0.12
# Add the optional append-only provider when required
dotnet add package InterfaceDB.Storage.SegmentCore --version 1.0.0-preview.23
```

> **Preview compatibility.** APIs and storage formats may change before stable `1.0.0`. Existing preview.22 files need no conversion for preview.23. For older encrypted stores, check the [ciphertext migration instructions](documentation/preview9-release-notes.md) and [encrypted field upgrade](documentation/preview15-release-notes.md) first.

Define a versioned interface in the application contract layer.

```csharp
using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;

[StorageScope(VersionTag = "1.0.0")]
public interface IPerson : IStoredContract<IPerson>
{
    [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.Prefix | SearchIndexMode.Suffix)]
    string Name { get; set; }

    [SearchIndex]
    int Age { get; set; }

    [SearchIndex(SearchIndexMode.Exact)]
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

Use the [`PersonOptions` configuration](documentation/getting-started.md#3-configure-the-repository) and an empty data directory. Register the File provider at the composition root and resolve the repository abstraction.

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

### Tune indexes for your queries

The last query returns Jane. `Age` uses the numeric defaults of exact and range. `Name` supports equality and both ends of the string. `Role` uses equality only. Explicit flags replace the defaults. For example, to speed up `Contains` searches, add `SearchIndexMode.Contains` to the existing flags on `Name`. Each extra mode takes memory and adds work to updates.

- [Check the query plan](documentation/indexes.md#check-what-a-search-can-do) and [change modes on an existing store](documentation/indexes.md#change-an-index-on-an-existing-store).
- [Choose a different index implementation for a database](documentation/indexes.md#use-the-same-interface-in-two-databases) or [save a restart copy](documentation/local-search-indexes.md). These choices are independent.
- [Follow a TCP query](documentation/indexes.md#follow-one-search-from-the-host-to-the-app) to see which filters run on the host, which run on the client and how permissions apply.

## Query across local repositories

Register each local repository as usual. With one store per contract, this attribute on
`IOrder` automatically links an order to its customer.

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
- [Atlas](documentation/atlas-storage-provider.md) partitions by physical key prefix. [Memory](documentation/memory-repository.md) supports optional [batched delivery](documentation/memory-repository.md#batch-delivery) to backing stores.
- [Storage migration](documentation/storage-migration.md) from File to SegmentCore with verification and recovery.
- Single- and multiple-object logical cardinality.
- GUID v7, sequential, and custom storage identity factories.
- Single and concurrent bulk saves, delete, existence, streaming, first, and single-result APIs.
- Polymorphic concrete type recovery.
- Exact, range, ordinal prefix, suffix and substring searches. Field-encrypted properties are excluded from search indexes.
- Cost-aware `AND` intersections, safe `OR` unions, bounded ranges, residual predicates, and query-plan diagnostics.
- File change watching and [disposable subscriptions with injectable notification handlers](documentation/repository-notifications.md#inject-a-local-handler).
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

## Mobile And Apple Platforms

The `InterfaceDB` and `InterfaceDB.Storage.SegmentCore` packages can be consumed by .NET 10
Android, iOS, and Mac Catalyst applications, as well as ordinary .NET 10 macOS processes. Android
previously passed a trimmed Release/Mono AOT emulator qualification covering file-provider and SegmentCore
save, checkpoint, reopen, and indexed lookup. Apple target-framework consumers compile cleanly;
final iPhone and Mac runtime durability qualification still requires a Mac with Xcode. See the
[SegmentCore platform guidance](documentation/segment-core-storage-provider.md#android-support)
before selecting a mobile data root or application-lifecycle policy. The [preview.23 checks](documentation/preview23-validation.md) did not exercise mobile devices.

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

- [All guides, measurements and releases](documentation/README.md)
- [Preview.23 changes and upgrade checklist](documentation/preview23-release-notes.md)
- [Index modes, provider extensions and startup options](documentation/indexes.md)
- [Storage migration and recovery](documentation/storage-migration.md)
- [Notifications](documentation/repository-notifications.md) and [telemetry](documentation/telemetry.md)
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
- [Roadmap](documentation/roadmaps.md)

## Build And Verify

For everyday edits, run `pwsh -File ./Scripts/Test-Changed.ps1`. Add `-List` to
preview the affected tests or `-Watch` to rerun them as you save. See
[Local verification](CONTRIBUTING.md#local-verification) for the selection rules.
NuGet releases run the complete test inventories.

### Full local verification

Use .NET SDK 10.0.401 or a compatible newer feature band selected by `global.json`. The contract analyzers require Roslyn 5.9. Older compiler hosts can skip them with `CS9057`. They run during Debug and Release compilation and add no runtime database work.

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

Review the [complete release history](documentation/README.md#earlier-releases) when upgrading across several previews. Earlier package counts and setup instructions apply to those versions.

| Preview | What changed | Verification |
| --- | --- | --- |
| [22](documentation/preview22-release-notes.md) | RadixForge 1.2.0 | [Index benchmarks](documentation/radixforge-sql-20261221.md) |
| [21](documentation/preview21-release-notes.md) | Engine and storage modules, Memory, notifications and network managers | [Checks](documentation/preview21-validation.md) |
| [20](documentation/preview20-release-notes.md) | User access, scoped encryption and [rollback protection](documentation/security-maintenance.md) | [Checks](documentation/preview20-validation.md) |
| [19](documentation/preview19-release-notes.md) | Local relationships and indexed joins | [Checks](documentation/preview19-validation.md) |
| [18](documentation/preview18-release-notes.md) | TCP discovery, Protobuf and [serializer comparisons](documentation/performance-protobuf-sql-20261104.md) | [Checks](documentation/preview18-validation.md) |
| [17](documentation/preview17-release-notes.md) | All implemented modules under MIT | [Checks](documentation/preview17-validation.md) |
| [16](documentation/preview16-release-notes.md) | File consistency, locking and migration imports | [Checks](documentation/preview16-validation.md) |
| [15](documentation/preview15-release-notes.md) | Context-bound encrypted fields and host-owned revisions | [Checks](documentation/preview15-validation.md) |
| [14](documentation/preview14-release-notes.md) | Connection recovery and native accounts | [Checks](documentation/preview14-validation.md) |
| [13](documentation/preview13-release-notes.md#breaking-upgrade-from-preview12) | Tenant and group policies | [Checks](documentation/preview13-validation.md) |
| [12](documentation/preview12-release-notes.md) | Committed cache reads, storage corrections and telemetry | [Checks](documentation/preview12-validation.md) |

#### Preview.11 Changes

Preview.11 introduced the public TCP and authentication packages with shared configurable envelope serialization. See the [preview.11 upgrade guide](documentation/preview11-release-notes.md).

#### Preview.10 Changes

Preview.10 added subscription readiness, running contract-version reporting, provider-owned revision clocks, updated dependencies and native SegmentCore migration fixes. Encrypted properties are restored before conversion, and incorrect canonical source versions are rejected. See the [preview.10 release notes](documentation/preview10-release-notes.md) for API compatibility and upgrades from preview.8 or preview.9.

#### Preview.9 Security Changes

Preview.9 introduced context-bound encrypted writes, a 256 MiB default stored-object limit, default rejection of legacy non-`IDB` typeless payloads, frozen per-contract runtime-type allowlists, deterministic named encryption registration, and safeguards that keep encrypted fields out of persistent search indexes. Encrypted SegmentCore repositories keep search indexes in memory and purge stale plaintext catalog artifacts.

SegmentCore backup and restore reject observed links and reparse points. Restore accepts only known canonical manifest paths and has configurable manifest, file-count, per-file, aggregate-byte, path-depth, duration, and free-space admission through `SegmentCoreRestoreOptions`. The default reserve is 64 MiB.

Encrypted stores from preview.8 or earlier need a controlled upgrade. Retain a verified pre-upgrade backup, enable `AllowContextlessPayloadMigration`, and convert every encrypted payload as `IDBE` v3. The File provider supplies a full-store rotation operation. SegmentCore requires complete record enumeration/materialization followed by checkpoint and integrity verification. Reopen in strict mode and enumerate again before disabling the migration window. Preview.8 cannot read v3 ciphertext. The detailed [preview.9 release notes](documentation/preview9-release-notes.md) include rollback and migration guidance.
