<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

[Getting started](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/getting-started.md) · [Choose a task](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/topics.md) · [Preview changes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md)

InterfaceDB is a source-available interface database for .NET 10, built on SOLID principles. Define a versioned C# interface and use it to save, search and subscribe to changes across its implementations. Your services depend on that contract. Dependency injection supplies the storage provider.

A home delivery and a store pickup can share one `IOrder` repository. With publish/subscribe enabled, one save can update a tracker for that order and a dispatch board for all orders. The order service never has to call either screen.

[How subscriptions work](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/repository-notifications.md) · [Try the two views](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/orders-demo.md)

The [serializer guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/serializer-configuration.md) covers default MessagePack registration, optional Protobuf envelopes and custom serializers. Keep encoding choices in the application's DI registration so repositories can use the same contracts.

## Preview.25

[Run the catalogue](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/source-catalogue.md) to edit a product, search by text or similarity and follow a continuation. The [API guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/current-source.md) covers the new namespaces, diagnostics, change tracking and serializer options. For upgrades, review the [namespace changes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/namespace-hierarchy.md) and rebuild all dependent projects together.

## Filter rows

Declare `[SearchIndex]` on the properties read by repository filters. The included C# analyzer flags unindexed fields (IDB006) and opaque whole-row calls (IDB007). Run extra application checks with LINQ on the returned stream, for example `orders.QueryManyAsync(o => o.Number == "A104").Where(o => o.Status == "Packed")`. Here only `Number` needs an index.

Both query and search predicates use expression trees. Rebuild providers and callers together. See [indexed filters and client-side refinement](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/indexed-filters.md) for migration guidance.

## Save your first order

[Getting started](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/getting-started.md) · [Orders.cs](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/examples/Orders.cs)

Save `Orders.cs` in an empty folder. From that folder run this command twice with the .NET 10 SDK. The file includes its package references and startup code.

```powershell
dotnet run --file Orders.cs
```

On the first run, the application prints `Saved one order` and `A104 is Packed`. On the second run, it reads the saved order and prints only `A104 is Packed`.

The working part of the file uses an initialized `IRepository<IOrder>` named `orders`. This is a single-caller example. The check before saving does not enforce uniqueness for concurrent callers.

```csharp
if (await orders.QueryFirstAsync(o => o.Number == "A104") is null)
{
    await orders.SaveAsync(new HomeDelivery { Number = "A104", Status = "Packed" });
    Console.WriteLine("Saved one order");
}

var order = await orders.QueryFirstAsync(o => o.Number == "A104");
Console.WriteLine($"{order?.Number} is {order?.Status}");
```

[Add a collection point for store pickup](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/orders.md) · [Subscribe to changes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/events.md) · [Link an order and its customer](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/links.md) · [Choose another task](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/topics.md)

## Use an existing .NET 10 project

```powershell
dotnet add package InterfaceDB --version 1.0.0-preview.25
dotnet add package Microsoft.Extensions.DependencyInjection --version 10.0.16
```

For a project-based example, [register a repository and its allowed implementations](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/getting-started.md).

## Which package should I start with?

| Use case | Selection |
| --- | --- |
| A local app | Start with InterfaceDB. The engine modules and MessagePack provider restore automatically. Choose File for persistent records or Memory for a resident set. Memory-only data disappears on restart. |
| A log-based store | Add Storage.SegmentCore or Storage.Atlas. Choose explicitly. Each has its own storage layout and maintenance behavior. A change of provider needs a planned transfer. |
| An online app | Use Transport for a live, authenticated TCP connection. It pulls in Authentication and SegmentCore. The basic connector creates no durable device replica. |
| An offline app | Use Repositories for local and remote coordination. Add Transport.Repositories for a server-managed TCP setup or peer relay. Review account scope, queued edits and conflict handling. |
| A provider author | Use the engine contracts to supply an implementation through dependency injection. Normal app users can keep a reference to the main package. |

## Indexes, access and relationships

[Choose property indexes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/indexes.md) for equality, ranges, prefix, suffix and substring searches. The [Getting Started example](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/getting-started.md) saves three implementations and checks an actual plan. You can register separate factories for lookup algorithms and the resident index rows by database key.

Use [ordered reads by record ID](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/record-batches-and-tcp-tracing.md). Use `IStoredContract<T>` directly. Test a backup against the [required formats](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/current-runtime.md) and upgrade TCP clients and hosts together. Restore and rebuild the full application to pick up the [core and storage libraries](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/engine-modules.md).
You can use a [Memory repository](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/memory-repository.md) and [inject notification handlers](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/repository-notifications.md#inject-a-local-handler).

Declare user, membership or shared access on a stored interface with [StorageAccess](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/repository-access.md). The matching TCP host enforces the declaration. Local stores can opt into [rollback protection](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/security-maintenance.md).

[Local relationships](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/relationships.md)
allow an application to join two named stores or ask which source objects have a match.
Use `[StorageRelationship]` for automatic linking or `AddRelationship` for explicit mappings.
The stores keep their own versions, serializers and revisions.

[Configure a login](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/security.md) · [Separate user or tenant data](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/scope.md) · [Protect stored data](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/encryption.md)

## Word and vector search

Declare `SearchIndexMode.FullText` or `SearchIndexMode.Vector` explicitly. For a Next button, use [`QueryPageAsync`](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/query-pages.md). Supply `match` for one list or `branches` for several views of that same page. Use `SearchIndexesAsync` with `MultiIndexQuery<T>` for a common indexed filter, one or more searches and evidence per match. The application supplies the embedding model. [Choose search modes and group the results](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/storage-text-search.md).

## Tracking edits

For a new object, call `person = await repository.SaveAsync(person)`. After a read or save, `person.IsChanged` reports local edits. Use `await person.PersistChangesAsync()` to skip clean objects before any network call. Check the result's `Exception` and continue with `result.Entity`. To discard edits, use `person = await person.RejectChangesAsync()`. See [tracking strategies, generated C# setters and batch saves](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/unchanged-saves.md#checking-an-object-while-editing).

## Revision-checked saves and deletes

The next examples use `IPerson` from the [project setup guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/getting-started.md).

Every stored envelope carries `RevisionTimestampUtcMicroseconds`. A loaded object saves or deletes only when its expected revision matches the committed version. If another editor changed or deleted it, the stale operation is rejected. A new object without an envelope inserts only when its physical identity is absent.

```csharp
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Repositories;

person.Name = "Updated";
try
{
    person = await repository.SaveAsync(person);
}
catch (WriteConflictException<IPerson> conflict)
{
    var current = await conflict.ReadCurrentAsync();
    // Fresh isolated value, or null after deletion.
    // Decide whether to discard or reconstruct the edit; do not retry blindly.
}
```

Use the returned saved entity for subsequent edits. Its revision is persisted with its payload. Rejection does not advance the caller's revision, and an old copy cannot recreate a deleted entity. Separate editors should use separate object copies; revision checks do not make shared mutable application objects thread-safe.

The token advances despite equal clock ticks or wall-clock rollback. It is a local revision expressed in UTC microseconds, not a globally unique identifier or exact event-time guarantee. The `.idb-revision-clock` sidecar belongs in backups.

Existing-key metadata writes require an explicit `EnvelopeWriteCondition`; the overload without a condition is insert-only. Metadata-only acknowledgement checks revision and expected metadata bytes while preserving the committed entity/revision. Import is an explicit infrastructure operation with a destination precondition.

File bulk operations can report partial success through `IStorageBulkOperationResult`, including `SucceededIndexes` and `CommittedItems`. SegmentCore retains atomic coordinated batches. [Revision, metadata and bulk-write guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/envelope-revisions.md).

## Local repository notifications

Enable observation in the policy used to register the repository.

```csharp
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories.Notifications;

var policy = StoragePolicy.Default with
{
    RepositoryNotifications = new RepositoryNotificationOptions()
};
// Apply policy to the contract configuration/registration.
// This does not change the chosen durability mode.
```

Resolve notifications with the same DI key as the repository.

```csharp
using Microsoft.Extensions.DependencyInjection;

var notifications = provider.GetRequiredKeyedService<
    IRepositoryNotifications<IPerson>>(databaseKey);
using var subscription = notifications.SubscribeChanged(change =>
{
    Console.WriteLine(string.Join(", ", change.ChangedProperties));
    return ValueTask.CompletedTask;
}, person => true);
await subscription.Ready;
// Take the initial application snapshot after registration is ready.
```

- Created carries the new committed entity. Changed carries committed after-values and top-level changed-property names. Deleted carries the last committed values without an attached envelope.
- Each subscriber receives an isolated payload. Initial loading, unchanged contract values, rejected writes and metadata-only acknowledgement do not invent entity-change events.
- Filters select event values. Changed uses after-values; subscriptions do not maintain live-query enter/leave membership.
- Callbacks run asynchronously after storage/index publication, outside mutation locks. Marshal UI work to your application dispatcher.
- Own writes and causal descendants are suppressed by default to reduce feedback loops; explicit opt-in is available.
- Queues/concurrency are bounded. Overflow or observation/callback failure ends the affected subscription. Inspect `Completion`, requery and resubscribe after a gap; dispose subscriptions with their owning view/service.

Notifications are disabled by default and separate from physical envelope events. They observe writes through one owning repository instance; they are not durable replay, remote delivery or external-filesystem change history. Saving an old event object follows normal revision-conflict rules. [Notification guide and resource limits](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/repository-notifications.md).

## Retained editing and custom conflict strategies

Retained editing keeps original committed bytes available during an explicit editing session, including across newer writes and supported compaction. Ordinary reads and saves do not acquire historical leases.

```csharp
var editingPolicy = StoragePolicy.Default with
{
    RetainedVersions = new RetainedVersionOptions
    {
        LeaseDuration = TimeSpan.FromMinutes(5),
        MaximumLifetime = TimeSpan.FromMinutes(30),
        MaximumSessions = 256,
        MaximumRecords = 256,
        MaximumBytes = 64L * 1024 * 1024
    }
};
// Configure editingPolicy before opening the repository.
```

```csharp
await using var edit = await repository.BeginEditAsync(
    person.Envelope!.EnvelopeCacheKey);
edit.Working.Name = "Updated";
var committed = await edit.SaveAsync();
```

Working values, original reads and current reads are isolated. A successful session is single-use and releases its baseline. A rejected edit can still read its original version until disposal/expiry. Renewal is explicit and bounded; repository close or process restart invalidates handles. These are not restart-persistent offline drafts or full database history.

The free `IWriteConflictStrategy<T>` contract supports acceptance, structured rejection, resolved replacement or returning current state without a new write. A strategy requiring original data needs an explicit retained edit. Strict revision equality remains the default; enabling retention does not automatically merge changes. Keep custom decisions bounded and non-reentrant. [Retained editing and custom-strategy examples](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/retained-editing.md).

## Compaction policies, budgets and summaries

The core supplies cleanup policy evaluation, candidate selection, activity/window hints, shared I/O budgets, scheduling and bounded maintenance notifications. Constructing these objects does not itself start a worker or scan files.

SegmentCore integrates `ICompactionMaintenance<T>` for advisory estimation, manual execution and provider-owned background scheduling. Policies include `ThroughputFirst`, `IdleIncremental`, `SpaceFirst` and `ManualWindowed`. Share a budget between stores when they should share limits. Manual requests still obey engine safety and working-space checks.

Default cleanup remains `SlicedAppend`. Optional `IndependentOutput` copies selected records into separate immutable files while foreground writes continue on their normal logs. It protects newer writes, active readers and retained editing baselines. Both modes require mutation WAL. Snapshot, checkpoint, publication and retirement pauses remain; some metadata/durability I/O is outside byte-rate limiting.

Physical relocation does not change entity revisions or emit Created/Changed/Deleted. Separate summaries report work, deferral, reclaimed space and failures. Failed file retirement can produce partial cleanup. Existing automatic maintenance continues unless a new schedule is configured. [Maintenance configuration and guarantees](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/compaction-maintenance.md).

## Upgrade, backup and rollback

**Preview.25 requirements.** Use a matched client, server and set of providers.
Default SegmentCore stores created with preview.20 and preview.23 do not open
with preview.25. Check the [upgrade requirements](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/current-runtime.md#segmentcore-upgrade-checks) first.
The built-in MessagePack serializer accepts typed `IDB6` records. Protected stores
require context-bound `IDBE` v3 records and fields. The package has no old-format
reader or conversion tool.

Stop writers and finish pending edits first. Keep the original program, keys,
witness and a verified full backup. Check an isolated copy before switching
a live database. For an unsupported store, retain the original environment.
Current application contract upgrades, provider transfers and key rotation
continue to operate on supported data.

The default runtime-type allowlist contains closed concrete implementations declared in the contract assembly. Before upgrading, inventory every concrete type already stored and pass an explicit `StoredRuntimeTypeAllowlist<TContract>` when implementations live elsewhere or the application requires a narrower set.

Keep File sidecar write locks enabled, including Performance mode. Back up the whole quiescent File root including its revision clock; use SegmentCore's point-consistent maintenance backup.

SegmentCore requires engine format **1.1** for both compaction strategies. Independent-file compaction remains opt-in. Switching strategies leaves the engine format unchanged. Verify a backup before deployment.

Qualify the target device and workload before critical deployment. Physical power-loss evidence and Apple-device qualification remain outstanding.

[27 December development benchmarks](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/tcp-comparison-20261227.md) · [Performance archive](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/performance-archive.md) · [Previous release checks (preview.24)](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview24-validation.md)

## Versions and support

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/README.md)

InterfaceDB runs on managed .NET 10.

[Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
