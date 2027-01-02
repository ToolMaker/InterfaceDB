<!--
Copyright (c) 2025-2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**InterfaceDB is a source-available database for .NET 10.** Define a C# interface, then use one repository to save objects, search across implementations and subscribe to changes. Choose Memory, File, SegmentCore or Atlas through dependency injection, or connect to a host over TCP.

[Get started](#getting-started) · **[27 December performance report](documentation/tcp-comparison-20261227.md)** · [Database results](#database-performance) · [Cache results](#cache-performance) · [Compare features](#compare-features) · [Documentation](documentation/README.md)

[Preview.25 release notes](documentation/preview25-release-notes.md) · [.NET 10](documentation/guide/getting-started.md) · [Choose packages](documentation/engine-modules.md#what-to-install) · [Licensing](documentation/licensing.md) · [File notices](NOTICE.md) · [Preview.25 on NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.25) · [Verification](documentation/preview25-validation.md) · [Release history](documentation/preview-history.md)

> **Upgrading to preview.25?** Review the [new licence terms](documentation/licensing.md) and [upgrade checklist](documentation/preview25-release-notes.md) before switching. Keep a verified backup, test a copy and rebuild hosts and clients together.

Preview.25 uses the [`InterfaceDB` namespaces](documentation/namespace-hierarchy.md). Both `Query*` and `Search*` use [indexed filters](documentation/indexed-filters.md). The examples below target `1.0.0-preview.25`. For the earlier release, use the [preview.24 walkthrough](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/guide/getting-started.md).

## What to try in preview.25

[Run the product catalogue](documentation/guide/source-catalogue.md) with .NET 10. The example creates products, undoes an edit, filters an indexed query and combines exact, full-text and vector matches across two pages. It requires no external model or database server.

| Task | Where to start |
| --- | --- |
| Save a new object or only pending changes | [Choose a write operation](documentation/current-source.md#pick-the-write-operation) · [Undo and change tracking](documentation/unchanged-saves.md) |
| Search by word, word prefix or semantic similarity | [Choose a search](documentation/current-source.md#choose-a-search) · [Supply a model](documentation/storage-text-search.md#register-an-embedding-model) |
| Return one entity per hit and inspect why it matched | [Combined results and groups](documentation/storage-text-search.md#query-once) · [Include or exclude modes](documentation/storage-text-search.md#return-just-the-entities) |
| Store long or protected text | [Compression and lazy reads](documentation/storage-text-search.md#compression-and-lazy-access) · [Protected indexes](documentation/storage-text-search.md#search-protected-fields-deliberately) |
| Browse an ordered list or page through a combined search | [Page a query](documentation/query-pages.md) · [Choose a strategy](documentation/pagination-strategies.md) · [Measured costs](documentation/pagination-measurements.md) · [Replace a provider](documentation/query-providers.md) |
| Keep local reports up to date | [Local analytics](documentation/analytics.md) |
| Move existing code to this checkout | [Upgrade checklist](documentation/current-source.md#upgrade-an-existing-project) · [Storage and delivery](documentation/current-source.md#storage-and-delivery) |

## Getting started

A home delivery has a tracking code. A store pickup has a collection point. Both can implement `IOrder`, so a dispatch board can query one repository for all ready orders. With subscriptions enabled, the same save can also refresh the detail view for one order.

With the .NET 10 SDK, download [Orders.cs](documentation/examples/Orders.cs) into an empty folder and run it twice from that folder. The first run restores packages from NuGet and saves one order to a local file. The second reads the same order back.

```sh
dotnet run --file Orders.cs
```

Both runs should print `A104 is Packed`. Only the first should print `Saved one order`.

[Follow the walkthrough](documentation/guide/getting-started.md) · [Use an existing project](documentation/getting-started.md) · [Choose a storage provider](documentation/guide/storage.md) · [Explore by task](#explore-one-feature-at-a-time)

<details>
<summary>See the application code for the first save and read</summary>

This is the working part of the [complete example](documentation/examples/Orders.cs). Startup injects an `IRepository<IOrder>` named `orders`. The number check makes this single-caller example repeatable.

```csharp
if (await orders.QueryFirstAsync(o => o.Number == "A104") is null)
{
    await orders.SaveAsync(new HomeDelivery { Number = "A104", Status = "Packed" });
    Console.WriteLine("Saved one order");
}

var order = await orders.QueryFirstAsync(o => o.Number == "A104");
Console.WriteLine($"{order?.Number} is {order?.Status}");
```

</details>

The example declares `[SearchIndex]` on `IOrder.Number`. To check an unindexed status on the client, use `orders.QueryManyAsync(o => o.Number == "A104").Where(o => o.Status == "Packed")`. Both the C# analyzer and the runtime check the repository filter.

In preview.25, [saving an unchanged object](documentation/unchanged-saves.md) can keep its revision and skip the write. If an application needs a fresh revision on every save, set `SkipUnchangedSaves = false` in its storage policy.

For background saves, the [optional write queue](documentation/repository-write-queue.md) takes a private snapshot and returns a task for each save. Await that task to learn the outcome. See [sharing values between serialization and indexing](documentation/scalar-envelope-processing.md) for the optional embedded and TCP settings.

## Database performance

The dated results below describe the builds tested in December. The [current source changes](documentation/current-source.md) have not been measured in a new full comparison.

**[27 December 2026 · Full database and cache comparison](documentation/tcp-comparison-20261227.md)** · [Changes since 25 December](documentation/tcp-comparison-20261227.md#changes-since-25-december) · [Download the tables](documentation/measurements/2026-12-27/README.md)

SegmentCore with MessagePack completed **17,346 key reads/s with eight readers** and **875 updates/s with eight writers** in separate TCP tests. The eight writers shared 48 transactions for 384 updates. A different test with 32 readers and 16 writers completed **2,725 mixed calls/s**.

These results come from a development build with 10,000 records and one pass per configuration. The run preceded the final preview.24 TCP and storage changes. [Package verification](documentation/preview24-validation.md) covers correctness. A comparison of the shipped build still needs a fresh run.

### What changed since 25 December

For one client, the data and request sequence matched. The 948-row range took **11.7% less time** and an update took **8.3% less**. A key lookup took **24.0% more time**. A later range after edits was also slower. The host settings changed, so the measurements alone cannot isolate the effect of a particular code change.

[![Median milliseconds for SegmentCore MessagePack over TCP, 25 and 27 December. The 948-row range fell from 8.615 to 7.606 ms and an update from 9.685 to 8.880 ms. A key hit rose from 0.550 to 0.682 ms.](documentation/measurements/2026-12-27/latency.svg)](documentation/tcp-comparison-20261227.md#one-client)

[Read the chart as a table, including p95 and sample counts](documentation/tcp-comparison-20261227.md#one-client)

Concurrent runs used different lengths. For example, the 48-client workload grew from 2,432 calls on 25 December to 4,864 on 27 December. The [side-by-side rates](documentation/tcp-comparison-20261227.md#concurrent-runs-on-both-dates) include both sample sizes.

### Comparing databases on 27 December

Each throughput column shows a separate test in **calls per second**. Higher is better. The last column shows the 95th percentile for updates during the mixed test, in **milliseconds**. Lower is better. SegmentCore MP uses MessagePack and PB uses Protobuf. Both use the native TCP protocol over TLS.

| Configuration | 8 readers · keys/s | 8 writers · updates/s | 48 clients · calls/s | Mixed update p95 · ms |
| --- | ---: | ---: | ---: | ---: |
| SegmentCore MP | 17,346 | 875 | 2,725 | 75.59 |
| SegmentCore PB | 18,935 | 829 | 3,121 | 60.62 |
| SegmentCore HTTPS | 20,589 | 359 | 2,686 | 60.50 |
| Atlas HTTPS | 19,637 | 339 | 3,140 | 52.76 |
| File HTTPS | 25,110 | 120 | 724 | 170.20 |
| PostgreSQL | 21,993 | 1,176 | 7,983 | 50.52 |
| SQL Server ADO.NET | 14,120 | 439 | 3,093 | 35.08 |
| SQL Server Dapper | 14,049 | 338 | 3,875 | 45.03 |
| MongoDB | 14,345 | 938 | 6,132 | 29.12 |

The mixed workload combined 32 readers making key lookups and 948-row range requests with 16 writers updating different records. PostgreSQL led that mix. For the eight-writer test, both native SegmentCore profiles handled more updates per second than either SQL Server route. The HTTPS rows include a JSON gateway. The providers used different persistence and acknowledgement settings.

[All 17 concurrent configurations](documentation/tcp-comparison-20261227.md#throughput-across-databases) · [Single-client timings in milliseconds](documentation/tcp-comparison-20261227.md#database-latency) · [Startup costs](documentation/tcp-comparison-20261227.md#startup-and-first-use) · [Test conditions](documentation/tcp-comparison-20261227.md#method)

### Previous single-client comparison

The [earlier database and cache tables](documentation/performance-tables-20261224.md) retain the December results for embedded storage, TCP, notifications and optional features. See the [25 December concurrency study](documentation/tcp-comparison-20261225.md) for the previous workload.

## Cache performance

[27 December 2026 · Cache results](documentation/tcp-comparison-20261227.md#caches) · The comparison used a **test-only RESP2 adapter** for InterfaceDB Memory over authenticated TLS. This adapter is for benchmarking only. It does not provide the native service’s session or record access checks. One get is median latency in microseconds. Each throughput column measures a separate four-client run.

| Memory only | One get · µs | 4 readers · records/s | 4 writers · records/s |
| --- | ---: | ---: | ---: |
| InterfaceDB Memory | 245.4 | 28,832 | 16,304 |
| Redis | 132.2 | 23,032 | 24,155 |
| Valkey | 130.3 | 22,586 | 21,698 |
| Garnet | 245.7 | 28,179 | 27,208 |

InterfaceDB Memory had the highest four-reader rate here. Redis and Valkey returned a single key sooner. With SegmentCore write-through enabled, InterfaceDB served **26,643 reads/s**. In write-behind mode, four writers received **17,697 acknowledgements/s**. Including the time to finish saving the queued records, the rate was **160 records/s**.

[Write-through and write-behind](documentation/tcp-comparison-20261227.md#backed-caches) · [Indexed searches](documentation/tcp-comparison-20261227.md#indexed-cache-searches) · [Cache restart checks](documentation/measurements/2026-12-27/cache-restart.csv) · [All performance reports](documentation/performance-archive.md)

## Compare features

The same interface defines what the application can store, search and subscribe to. For local views, that can remove a polling loop and a separate message service. The products below also support change notifications. The work your application must do differs.

The columns use specific products as examples. Each cell links to the relevant documentation. Some capabilities require a particular edition, topology, client library or configuration. A linked tool such as EF Core is optional.

| What you need | InterfaceDB · preview.24 | SQL Server · relational | MongoDB · document |
| --- | --- | --- | --- |
| Define the data | [Versioned C# interface](documentation/polymorphic-storage.md) shared by several implementations. | [Tables and columns](https://learn.microsoft.com/en-us/sql/relational-databases/tables/tables?view=sql-server-ver16). [EF Core](https://learn.microsoft.com/en-us/ef/core/modeling/inheritance) can map a class hierarchy. | [BSON documents](https://www.mongodb.com/docs/manual/core/document/). The [C# driver](https://www.mongodb.com/docs/drivers/csharp/current/serialization/polymorphic-objects/) can identify different types by a discriminator. |
| React to a save | [Local subscriptions](documentation/repository-notifications.md) for creates, edits and deletes. Filter one record or watch a contract. | [Query notifications](https://learn.microsoft.com/en-us/sql/connect/ado-net/sql/query-notifications-sql-server?view=sql-server-ver16) signal when a result may change. [Change tracking and CDC](https://learn.microsoft.com/en-us/sql/relational-databases/track-changes/track-data-changes-sql-server?view=sql-server-ver16) expose data changes. | [Change streams](https://www.mongodb.com/docs/manual/changeStreams/) deliver matching changes on replica sets and sharded clusters. |
| Refresh a remote view | [TCP subscriptions](documentation/tcp-repository.md#pubsub-and-reconnection) signal a refresh. Several edits can share a signal. | [SqlDependency](https://learn.microsoft.com/en-us/sql/connect/ado-net/sql/query-notifications-sql-server?view=sql-server-ver16) can tell a client to refresh a query. | [Watch a collection, database or deployment](https://www.mongodb.com/docs/manual/changeStreams/) and filter incoming events. |
| Control who sees data | [A host policy](documentation/repository-access.md) can select a user, family, tenant or shared dataset per interface. | [Row-level security](https://learn.microsoft.com/en-us/sql/relational-databases/security/row-level-security?view=sql-server-ver16) uses predicates to filter or block rows. | [Roles](https://www.mongodb.com/docs/manual/core/authorization/) grant operations on resources. Plan how tenant data is separated. |
| Choose storage | [File, Memory, SegmentCore or Atlas](documentation/engine-modules.md#what-to-install) per contract. An app can run embedded or use a TCP host. | [LocalDB](https://learn.microsoft.com/en-us/sql/database-engine/configure-windows/sql-server-express-localdb?view=sql-server-ver16) runs a local SQL Server Express instance. A server can also host the database. | [Run a database server](https://www.mongodb.com/docs/manual/administration/install-community/) and connect through a driver. |
| Search and connect records | [Property indexes](documentation/indexes.md), expression queries and [links between repositories](documentation/relationships.md). | [Indexes](https://learn.microsoft.com/en-us/sql/relational-databases/indexes/indexes?view=sql-server-ver16) and relational [joins](https://learn.microsoft.com/en-us/sql/relational-databases/performance/joins?view=sql-server-ver16) across tables. | [Field indexes](https://www.mongodb.com/docs/manual/indexes/) and aggregation with [`$lookup`](https://www.mongodb.com/docs/manual/reference/operator/aggregation/lookup/). |

<details>
<summary>Compare transactions, offline work, security, queues, memory, migrations, reporting and tools</summary>

| What you need | InterfaceDB · preview.24 | SQL Server · relational | MongoDB · document |
| --- | --- | --- | --- |
| Protect concurrent edits | [A stale revision](documentation/envelope-revisions.md) can reject a save or delete. Keep the record returned by a save. | [`rowversion`](https://learn.microsoft.com/en-us/sql/t-sql/data-types/rowversion-transact-sql?view=sql-server-ver16) can be used in a conditional update. | [Match the expected value](https://www.mongodb.com/docs/manual/core/write-operations-atomicity/) in an atomic document update. |
| Commit a batch | [SegmentCore](documentation/segment-core-transactions.md) and [Atlas](documentation/atlas-storage-provider.md) support atomic batches within one store. Independent stores stay separate. | [Transactions](https://learn.microsoft.com/en-us/sql/t-sql/language-elements/transactions-transact-sql?view=sql-server-ver16) can cover changes to multiple tables. | [Multi-document transactions](https://www.mongodb.com/docs/manual/core/transactions/) on supported deployments. |
| Work offline | [Local-first or remote-first](documentation/local-remote-repositories.md) with pending writes, reconnect and conflict handling. | [Merge replication](https://learn.microsoft.com/en-us/sql/relational-databases/replication/merge/merge-replication?view=sql-server-ver16) can synchronize updates between publishers and subscribers. | [Atlas Device Sync is deprecated](https://www.mongodb.com/docs/atlas/device-sdks/deprecation/). Choose another client sync path. |
| Sign in to a host | [JWT and Keycloak](documentation/jwt-authentication.md), [native database accounts](documentation/native-account-authentication.md) or configured certificate modes over TLS. | [Windows authentication or mixed mode](https://learn.microsoft.com/en-us/sql/relational-databases/security/choose-an-authentication-mode?view=sql-server-ver16) with SQL logins. | [Self-managed authentication](https://www.mongodb.com/docs/manual/core/authentication/) includes SCRAM. |
| Encrypt sensitive data | [Optional whole-record or field encryption](documentation/security.md) and [keys by scope](documentation/scoped-encryption.md). | [Transparent Data Encryption](https://learn.microsoft.com/en-us/sql/relational-databases/security/encryption/transparent-data-encryption?view=sql-server-ver16) for files and [Always Encrypted](https://learn.microsoft.com/en-us/sql/relational-databases/security/encryption/always-encrypted-database-engine?view=sql-server-ver16) for selected columns. | [Encryption at rest](https://www.mongodb.com/docs/manual/core/security-encryption-at-rest/) depends on deployment. [Client-side field encryption](https://www.mongodb.com/docs/manual/core/csfle/) protects selected fields. |
| Deliver work to a queue | [Inject a recipient](documentation/repository-notifications.md#inject-a-local-handler) to forward a message. Local delivery is in-process and can be lost. | [Service Broker](https://learn.microsoft.com/en-us/sql/database-engine/configure-windows/sql-server-service-broker?view=sql-server-ver16) supports database queues and messaging. | [Kafka source connector](https://www.mongodb.com/docs/kafka-connector/current/source-connector/) forwards changes from a change stream. |
| Keep data in RAM | [Memory repository](documentation/memory-repository.md) with optional write-through or write-behind. | [In-Memory OLTP](https://learn.microsoft.com/en-us/sql/relational-databases/in-memory-oltp/overview-and-usage-scenarios?view=sql-server-ver16) supports memory-optimized tables. | [In-memory storage engine](https://www.mongodb.com/docs/manual/core/inmemory/) is an Enterprise option. |
| Evolve the schema | [Contract migrations](documentation/migrations.md) are separate from [changing providers](documentation/storage-migration.md). | [EF Core migrations](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/) are one way to apply schema changes. | [Schema versioning](https://www.mongodb.com/docs/manual/data-modeling/design-patterns/data-versioning/schema-versioning/) allows different document versions to coexist. |
| Group and summarize | [Studio groups](documentation/cache-and-groups.md#define-a-group) support count, sum, average, minimum and maximum over an approved view. | [`GROUP BY`](https://learn.microsoft.com/en-us/sql/t-sql/queries/select-group-by-transact-sql?view=sql-server-ver16) and SQL aggregates. | [`$group`](https://www.mongodb.com/docs/manual/reference/operator/aggregation/group/) in an aggregation pipeline. |
| Design and inspect | [Interface DB Designer](documentation/studio.md) scans C# source, designs interface drafts and shows approved records in a read-only viewer. | [SQL Server Management Studio](https://learn.microsoft.com/en-us/ssms/sql-server-management-studio-ssms) for development and administration. | [Compass](https://www.mongodb.com/docs/compass/current/) for exploring and managing documents. |

</details>

<details>
<summary>Compare local use and change delivery with SQLite and RavenDB</summary>

| What you need | InterfaceDB · preview.24 | SQLite · relational | RavenDB · document |
| --- | --- | --- | --- |
| Start locally | [Register one repository](documentation/getting-started.md) in the .NET app. | [Embedded engine](https://sqlite.org/serverless.html) with [tables](https://sqlite.org/lang_createtable.html) in a file or [memory](https://sqlite.org/inmemorydb.html). | [Run an embedded server](https://docs.ravendb.net/7.1/server/embedded/) and use a [document session](https://docs.ravendb.net/7.2/client-api/session/what-is-a-session-and-how-does-it-work). |
| See changes | [Disposable subscriptions](documentation/repository-notifications.md) for writes through one local owner. TCP sends refresh hints. | [Update hook](https://sqlite.org/c3ref/update_hook.html) on one connection for affected rowid tables. A callback can precede commit. | [Changes API](https://docs.ravendb.net/7.2/client-api/changes/how-to-subscribe-to-document-changes?lang=csharp) can watch a document, ID prefix, collection or all documents. |
| Share changes | [Local and remote sync](documentation/local-remote-repositories.md) can catch up from a saved position. | [Session extension](https://sqlite.org/sessionintro.html) can record and apply changesets. The app arranges transport. | [Data subscriptions](https://docs.ravendb.net/7.2/data-subscriptions/overview) send matching documents to workers in batches that require acknowledgement. |
| Index and query | [Property indexes and relationships](documentation/indexes.md). | [Indexes](https://sqlite.org/lang_createindex.html) and [SQL SELECT](https://sqlite.org/lang_select.html) with joins. | [Indexes](https://docs.ravendb.net/7.2/indexes/creating-and-deploying) can be explicitly defined for a document query. |
| Commit edits | [Revision checks](documentation/envelope-revisions.md) and provider-specific atomic batches. | [Transactions](https://sqlite.org/lang_transaction.html) support multiple readers and one writer at a time. | [SaveChanges](https://docs.ravendb.net/7.2/client-api/session/what-is-a-session-and-how-does-it-work) batches session changes. [Optimistic concurrency](https://docs.ravendb.net/7.2/client-api/session/configuration/how-to-enable-optimistic-concurrency) is configurable. |
| Restrict access | [Hosted data boundaries](documentation/repository-access.md) or an embedded app that manages access locally. | [Operating system file permissions](https://sqlite.org/omitted.html) protect the database file. The app handles user policies. | [Certificates and database permissions](https://docs.ravendb.net/7.2/server/security/authorization/security-clearance-and-permissions) for secured servers. |
| Protect files | [Opt-in encryption](documentation/security.md) for a full record or selected fields. | [SQLite Encryption Extension](https://sqlite.org/see/) is available separately. | [Database encryption at rest](https://docs.ravendb.net/7.2/server/security/encryption/encryption-at-rest) is configurable. |

</details>

<details>
<summary>Explore all InterfaceDB features by task</summary>

| Area | What you can do | Learn more |
| --- | --- | --- |
| Data model and storage | Define a versioned interface. Register more than one implementation, choose a physical identity strategy, store one or many records per logical key and resolve several named repositories for the same interface. | [Explore contracts](documentation/polymorphic-storage.md) · [Keys and cardinality](documentation/architecture.md#storage-object-cardinality) · [Register named stores](documentation/configuration.md#multiple-databases-for-one-contract) |
| Reads and writes | Save individually or in batches, read up to 1,024 known record IDs in order, stream matches and delete against a saved revision. Retained editing and a three-way merge are opt-in. | [Repository API](documentation/architecture.md#repository-api) · [Ordered reads](documentation/record-batches-and-tcp-tracing.md) · [Retained edits](documentation/retained-editing.md) · [Conflict handling](documentation/conflict-resolution.md) |
| Persistence and maintenance | Pick a File write policy. SegmentCore offers a write-ahead log, transactions, checkpoints, bounded compaction, backup and restore. Atlas partitions physical keys across groups. | [File settings](documentation/configuration.md#storage-policy) · [Transaction protocols](documentation/segment-core-transactions.md) · [Maintenance](documentation/compaction-maintenance.md) · [Atlas](documentation/atlas-storage-provider.md) |
| Search and indexing | Choose exact, range, ordinal prefix, suffix or substring search. The planner can intersect or combine candidates, then check the full expression. Inspect the plan and configure restart behavior for eligible stores. | [Search modes](documentation/indexes.md) · [Query plans](documentation/query-planning.md) · [Restart options](documentation/local-search-indexes.md) |
| Change handling | Observe creates, edits and deletes locally. Select by business fields, inject handlers and dispose subscriptions. TCP clients receive refresh hints. File watching is a separate feature. | [Notifications](documentation/repository-notifications.md) · [Remote refresh](documentation/tcp-repository.md#pubsub-and-reconnection) · [File watching](documentation/architecture.md#storage-change-watching) |
| Offline work | Choose local-first or remote-first behavior. Reconnect, reconcile pending edits and catch up after an interruption. A peer relay can serve disposable histories when a device holding them is available. | [Client sync](documentation/local-remote-repositories.md) · [Signed setups](documentation/server-managed-setups.md) · [Peer history](documentation/peer-replicated-repository.md) |
| Remote access | Use a hosted repository over TLS, reuse an eligible physical connection and submit bounded batches. Choose direct, peer or managed routing for supported scenarios. | [TCP client](documentation/tcp-repository.md) · [Connection recovery](documentation/tcp-connection-reliability.md) · [Routing](documentation/network-managers.md) |
| Identity and data protection | Set the sign-in mechanism, authorize operations, choose a user or group scope, protect remote writes and configure whole-record or field encryption. Rollback detection requires independent trusted state. | [Identity](documentation/repository-access.md) · [Proofs](documentation/tcp-record-access.md) · [Keys](documentation/security.md) · [Rollback checks](documentation/security-maintenance.md) |
| Formats and upgrades | Choose MessagePack or optional Protobuf. Limit stored runtime types, protect versioned contracts with analyzers and migrate data when the model or provider changes. | [Formats](documentation/serializer-configuration.md) · [Allowed types](documentation/configuration.md#stored-runtime-types) · [Contract changes](documentation/migrations.md) · [Move data](documentation/storage-migration.md) |
| Observation and reports | Inspect records and relationships, group a result, maintain indexed reports, cache totals or pages separately, and collect application-owned metrics, traces or failure logs. | [Designer](documentation/studio.md) · [Grouping](documentation/cache-and-groups.md) · [Local analytics](documentation/analytics.md) · [Diagnostics](documentation/telemetry.md) |

</details>

Use [relationships](documentation/relationships.md) to join independent local repositories. [TCP and composed endpoints](documentation/relationships.md#link-a-tcp-or-composed-repository) require explicit authorization and bounded snapshots. Each store retains its own transaction boundary. See [transaction management](documentation/transaction-management.md) for commit, rollback and delete behavior and [index placement](documentation/index-placement.md#choose-when-to-update-the-index) for optional coordination.

## Explore one feature at a time

| I want to… | Start here |
| --- | --- |
| [Edit an order or add a second implementation](documentation/guide/orders.md) | Try one edit, see why the saved revision matters, or add store pickup. |
| [Notify a screen when a record changes](documentation/guide/events.md) | Follow one order or subscribe to every order in the repository. |
| [Search faster or link two repositories](documentation/guide/search.md) | Start with the order number. Add a relationship when you need a customer. |
| [Choose storage and caching](documentation/guide/storage.md) | Keep files, switch to Memory or evaluate SegmentCore and Atlas. |
| [Connect another device](documentation/guide/connect.md) | Choose a live TCP connection, an offline copy or peer delivery. |
| [Add authentication and protect data](documentation/guide/security.md) | Start with JWT and Keycloak, username and password, account isolation or encryption. |
| [Change the model or move an existing store](documentation/guide/migrate.md) | Choose contract versioning, provider migration or key rotation. |
| [See the data and measure performance](documentation/guide/tools.md) | Inspect interfaces, create a group, trace a query or compare databases. |

<details>
<summary>How does one save reach both views?</summary>

The [two-view example](documentation/orders-demo.md) injects two handlers and an `IRepositoryNotifications<IOrder>` into the code that connects them. The views wait for registration before reading the first value.

```csharp
using var tracking = events.SubscribeChanged(tracker, o => o.Number == "A104");
using var operations = events.SubscribeChanged(dashboard, _ => true);
await Task.WhenAll(tracking.Ready, operations.Ready).WaitAsync(timeout.Token);
```

The order service only needs the repository and the order it loaded.

```csharp
order.Status = "Ready";
order = await orders.SaveAsync(order);
```

**Try changing A104 to Ready.** With publish/subscribe enabled, its tracker and the dispatch board each get one change. B205 reaches only the board. Closing the tracker leaves the board running. Adding a third subscriber requires no change to the order service.

Use [created, changed and deleted events](documentation/repository-notifications.md#event-and-payload-contract) with a callback or an injected [`INotificationHandler<TEvent>`](documentation/repository-notifications.md#inject-a-local-handler). Change detection looks at top-level contract properties. A field specific to one implementation cannot trigger a changed event on its own.

Local callbacks run asynchronously in the owning process. A save does not wait for each callback. If a subscription ends, resubscribe and reload the view. Over [TCP](documentation/tcp-repository.md#pubsub-and-reconnection), several changes can produce one refresh signal. The client then reads the current data it is allowed to see.

**Where queues fit.** An application handler can forward a message to a broker today. A crash between saving and sending can lose that message. Use a separate durable delivery mechanism for work that must survive a restart, such as dispatching a paid order.

</details>

<details>
<summary>Where do the records live?</summary>

| Provider | When it fits | How it stores records |
| --- | --- | --- |
| [File](documentation/getting-started.md) | A local database with individually accessible files. | One record per file in a versioned directory. |
| [SegmentCore](documentation/segment-core-storage-provider.md) | Frequent writes and atomic batches within a store. | An append-only log with checkpoints, recovery and compaction. |
| [Atlas](documentation/atlas-storage-provider.md) | A workload that benefits from independent groups of writes. | Partitions data by physical key prefix across storage groups. |
| [Memory](documentation/memory-repository.md) | The complete working set fits in RAM. | Memory only, write-through to backing stores, or ordered background writes. |

A shopping cart can live in Memory while orders use SegmentCore. With write-through, the backing stores confirm before the change becomes visible in memory. With write-behind, RAM accepts the change first. A process failure can lose pending writes. Moving existing records to a different provider requires a [data migration](documentation/storage-migration.md).

In the current source, [exact ID batches and TCP diagnostics](documentation/record-batches-and-tcp-tracing.md) cover reads by known physical IDs, concurrent updates and the trace events for each stage.

For remote access, use an [online TCP repository](documentation/tcp-repository.md) without a local replica. For offline work, [compose a local and remote repository](documentation/local-remote-repositories.md) and choose local-first or remote-first reads. The client manages reconnection and catch-up. Revision checks detect stale edits.

A [`StoragePolicy`](documentation/configuration.md#storage-policy) applies per repository. Start with `Portable`, `LowMemory`, `HighThroughput` or `WindowsNvme`. Set concurrency, batch sizes, caching, notifications and durability to suit the workload. MessagePack is the default serializer. [Protobuf](documentation/protobuf-serialization.md) is optional.

</details>

<details>
<summary>How are accounts, memberships and encryption handled?</summary>

An embedded app can run without a login service. A hosted database can use TLS with either of these sign-in options.

- **[JWT access tokens](documentation/jwt-authentication.md)** from an identity provider such as Keycloak. The host validates the signature, issuer, audience and token lifetime.
- **[Native username and password](documentation/native-account-authentication.md)** with server-managed accounts and salted password hashes in an encrypted credential store. Optional login per TLS connection still checks status, expiry and permissions on each operation.

The host checks what the caller can do, then uses a [data access policy](documentation/data-access-policies.md) to decide which records the caller can reach. A private order history can belong to one account, a family calendar to verified members, and a product catalogue to all authorized readers. The server enforces the boundary before returning records. A subscriber filter only chooses which events interest that subscriber.

Declare [user, membership or shared access](documentation/repository-access.md) per interface and configure the corresponding server policy. Native multi-account hosts require a partition policy for each store. [Encryption at rest](documentation/security.md) is a separate opt-in choice for complete records or selected fields. See [scoped keys and key migration](documentation/scoped-encryption.md).

</details>

<details>
<summary>Where does a search run?</summary>

Index a number for exact matches, a date for ranges, or text for prefix, suffix and substring searches. Inspect a local plan with `ExplainSearch`. You can change the [index algorithm and the in-memory index repository](documentation/indexes.md#replace-one-part-at-a-time-with-di) independently. [Relationships](documentation/relationships.md) match keys across repositories. A [placed index](documentation/index-placement.md) puts selected fields in a dedicated local or TCP repository and returns current objects from the source.

Indexes work in memory. Eligible SegmentCore and Atlas stores can save a [catalog for restart](documentation/local-search-indexes.md). TCP hosts can opt into encrypted index checkpoints. [Startup choices](documentation/local-search-indexes.md#choose-a-recovery-strategy) control validation, replay and rebuild. [Property access policies](documentation/query-access.md) can restrict both field use and returned data. With [server search](documentation/tcp-repository.md#server-side-search) enabled, the host can narrow a query using permitted indexed fields. The client checks the complete predicate. Some expressions still need the full authorized dataset.

</details>

## Support and project direction

Open a C# folder in [Interface DB Designer](documentation/studio.md) to inspect interfaces, compare versions and draft new contracts. In the [Architecture view](documentation/studio.md#explore-the-architecture), browse namespace roots and check branches to map how they use each other. Switch to projects or interfaces, filter by relationship and follow the arrows to the C# source. Use the sample or a connected workspace to inspect approved records.

The [hardware selection proposal](documentation/roadmaps.md#future-hardware-profile-detection-manager) would select a storage profile automatically when enabled. Today you choose the profile. Application handlers can forward messages to a queue. Durable queue delivery is a possible extension.

Preview.25 runs on managed .NET 10. The [first stable NuGet release](documentation/releasing.md#package-versioning) is planned as **10.0.0** to reflect the .NET 10 baseline.

The project plans future Rust engine work. Long-term support for the C# repository remains undecided, with no retirement date set.

[Mobile platform guidance](documentation/segment-core-storage-provider.md#android-support) covers Android, iOS and Mac Catalyst. Mobile device qualification remains open for preview.24.

**Upgrading a TCP application?** Synchronize pending edits, back up the data and keys, and upgrade clients and hosts together. Review the [upgrade steps](documentation/preview25-release-notes.md) and [remote write guarantees](documentation/tcp-repository.md#when-a-remote-save-succeeds).

**Opening older encrypted data?** Keep the original software, keys and a verified backup. Preview.24 requires context-bound records and fields. Check [current formats](documentation/current-runtime.md#required-formats) before opening a copy. The [preview.9 upgrade guide](documentation/preview9-release-notes.md) documents that historical release.

[Documentation](documentation/README.md) · [Contribute](CONTRIBUTING.md#local-verification) · [Preview.24 verification](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview24-validation.md) · [Outstanding work](documentation/roadmaps.md#remaining-work)

## Licensing

Ernie Gunning owns InterfaceDB. This source tree uses the [InterfaceDB Source-Available License 1.0](LICENSE). You can self-host or build paid apps, AI agents and MCP integrations without royalties. Each graphical application using the database must display **Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB)** once on its own landing page. That credit also covers RadixForge included through InterfaceDB. A text-only tool needs no new UI. Keep branding out of prompts, answers and tool results.

Offering the database itself as a managed service requires separate written permission. Public forks and database distributions must credit InterfaceDB and Ernie Gunning. Section 2A restricts reverse engineering while allowing source review and ordinary debugging. See the [licensing guide](documentation/licensing.md) for examples, MIT components and written branding exemptions.

The [18 published preview.24 packages](documentation/preview24-validation.md#signed-archive-hashes) retain their [original MIT terms](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/LICENSE). [Voluntary sponsorship](SPONSORING.md) supports maintenance.

## Build and verify

If you are trying InterfaceDB for the first time, [run the single-file example](documentation/guide/getting-started.md). To change the library itself, start at the repository root.

<details>
<summary>Contributor checks and full local verification</summary>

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

Try the console application.

```powershell
dotnet run -c Release --project InterfaceDb.ConsoleApp
```

Use this quick check to measure how the managed engine restores records.

```powershell
.\Scripts\Test-ProductionGate.ps1 -Quick -Cache metadata
```

Generated traces, BenchmarkDotNet artifacts, test data, and gate reports are intentionally ignored. Curated, reproducible results belong in `documentation/performance-results.md`.

</details>

[Getting started](documentation/guide/getting-started.md) · [Documentation](documentation/README.md) · [Preview changes](documentation/preview-history.md) · [Performance archive](documentation/performance-archive.md)
