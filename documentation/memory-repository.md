<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Memory repository

**Available from preview.21.** Reference `InterfaceDB` for `AddMemoryRepository`. NuGet restores `InterfaceDB.Storage.Memory` automatically. Use matching versions for any selected backing stores.

Use Memory when the complete authorized working set fits in RAM and the application needs normal `IRepository<T>` behavior. The same repository supports typed reads and writes, indexes, relationships, optimistic revisions, disposable notifications and reporting. Each registration has its own records and lifetime.

For example, an application can keep a shopping cart in memory and store orders in SegmentCore. It can also keep the entire orders repository in memory and forward changes to SegmentCore. Pick one configuration per dataset.

## Choose where to cache

First decide which copy owns a write and whether that write must survive a process exit. Then decide where reads should run. These choices are independent.

| Need | Choose | Who updates the copy? |
| --- | --- | --- |
| Disposable session data with the full repository API | `MemoryOnly` | This process. Each registration starts empty. |
| A full resident dataset with a confirmed local backing store | `WriteThrough` | The memory repository writes the backing stores before publishing. |
| Fast local acknowledgement and ordered persistence later | `WriteBehind` | One bounded worker drains accepted snapshots to the local backing stores. |
| Several pods or devices with durable edits during downtime | [LocalFirst](local-remote-repositories.md) | Each client journals local changes and subscribes to its authorized remote dataset. |
| Read the server while online, with an approved offline copy | [RemoteFirst](local-remote-repositories.md) | The client reads and commits remotely when online and refreshes the local copy. |
| Only a few pages or repeated report totals | [Studio cache policies](cache-and-groups.md) | The host checks access and generation before serving cached results. |
| Control how a provider retains decoded objects | `StoragePolicy.ObjectCacheMode` | The provider manages metadata, strong or weak references. Callers still receive isolated values. |

**Example with two pods.** Give each pod its own local store. Both clients connect to the same approved remote dataset. Pod A commits an edit locally, then synchronizes it. A remote notification prompts pod B to refresh the affected records. If B already has an unsynchronized edit, conflict handling applies. That interval is eventually consistent. An update becomes visible to B after the server accepts it and B processes the change. Clients own subscriptions and reconnect. They can resume from a valid cursor or refresh the authorized snapshot when necessary.

Two independent `MemoryOnly` registrations cannot coordinate this way. A shared TCP endpoint such as Redis is one remote service. Keeping a second copy in each application requires explicit client caching and an invalidation or synchronization strategy. An in-process hit, a network hit and a local write awaiting replication have different costs and guarantees.

A memory registration needs the **complete authorized dataset**. A partial page cache cannot answer a complete report or serve as the authoritative index. Query indexes remain maintained by InterfaceDB. The write modes described here persist **records**. They do not persist secondary index structures or promise instant restart.

## Keep secondary indexes in memory

The [resident index repository](indexes.md#replace-one-part-at-a-time-with-di) uses the same low-level memory primitives as the object repository. It has its own lifecycle. Changing `MemoryRepositoryOptions` affects stored application objects. Use the index factories and restart policy to configure index behavior.

Each indexed contract keeps its searchable values in a private in-memory repository. A save updates the affected entries and a delete removes them. Repeated queries use the same live index. The index stores keys and indexed values, so promoting a property to an index does not create a second copy of each application object.

To rebuild secondary indexes from committed records each time the repository opens, pass this policy when registering the repository.

```csharp
var policy = StoragePolicy.Default with
{
    UsePersistentSearchIndexCatalog = false
};
```

This setting applies to [embedded indexes](indexes.md). It disables the embedded restart copy. The [TCP comparison](tcp-comparison-20261224.md) separately tests both memory-only and saved host indexes. A process restart loses the index. Include the initial rebuild when measuring startup and time subsequent searches separately. A large dataset needs RAM for the indexed values and their lookup structures even with metadata-only object caching.

Record durability, primary storage keys, recovery, authorization and change notifications keep their existing behavior. A durable SegmentCore or Atlas store still recovers its records. If the records themselves are held only in `MemoryOnly`, both records and indexes start empty after a restart.

The default remains `true`. Eligible providers can restore a validated catalog to accelerate startup. With the setting off, a normal unencrypted open ignores any previous catalog and writes no replacement. Switching it back on validates the catalog against the store and index schema before reuse. Existing safeguards for encrypted stores still apply.

To save a derived copy in the background, use [local search index checkpoints](local-search-indexes.md). Embedded SegmentCore and Atlas take a write-behind interval on the storage policy. The TCP host has its own encrypted checkpoint store. A Memory repository's backing targets continue to receive records only.

## Who authenticates an index lookup?

An in-process index has no login of its own. The host authenticates the caller, checks permission for the operation and selects the allowed dataset before searching. A point lookup or a range of 200 results needs no additional JWT check inside the index for each key or row. Every new repository request still goes through the configured authorization path. This matches [OWASP guidance on checking permissions](https://cheatsheetseries.owasp.org/cheatsheets/Authorization_Cheat_Sheet.html#validate-the-permissions-on-every-request).

For example, two parents authorized to see the same family can use the same retained index. A parent in another family can have the identical record ID and a different value. The server must search that family's partition. A shared index is safe only for a view where every authorized reader of that partition sees the same indexed values. Each caller still needs their own permission and record proof. Never key an index by a raw token or treat an index hit as authorization. For a stable, plain projected view with a complete change feed, the server can opt in with `TcpSearchOptions.ReuseStableProjectedIndexes = true`. `MaximumCachedPartitions` bounds how many idle data partitions can retain an index. Setting it to zero disables retention. The choice is independent of the authentication provider. See [server-side search setup](tcp-repository.md#server-side-search) and [measurements of projected TCP index reuse](tcp-projected-index-reuse.md).

A separate network index service is a possible future deployment. Use a dedicated service account over TLS or [Keycloak client credentials](https://www.keycloak.org/docs/latest/server_admin/#_service_accounts) between trusted servers. The service credential identifies the calling service. It cannot determine which family a user may access. Restrict the service to approved datasets, bind each request to the partition selected by the repository and enforce session expiry and changes to access. Keep service credentials off phones and out of browser clients.

For a local-first application using [native account authentication](native-account-authentication.md#data-separation), supply a trustworthy `IClientAccountSession` when opening a server-approved setup. Signed setup approval, its expiry and the active account still apply on reads. The [cache comparison](memory-cache-comparison-20261223.md#account-checks) measures the extra online checks required without this guard.

## What a successful save means

| `MemoryWriteMode` | When `SaveAsync` returns successfully | What a new reader sees | What survives restart |
| --- | --- | --- | --- |
| `MemoryOnly` (default) | Memory accepted the change. | The new value. | Nothing from this registration. |
| `WriteThrough` | Every configured store confirmed, then memory published the change. | The previous value during delivery, then the new value. | The backing stores' confirmed state under their configured durability policies. |
| `WriteBehind` | Memory accepted the change and reserved space for ordered background delivery. | The new value immediately, even while a target is busy. | Only changes the backing stores persisted. Pending edits can be lost on a crash. |

Write-through describes **when the caller gets an acknowledgement**. Disk durability describes what that acknowledgement survives. For durable acknowledgement, select `WriteThrough` and set `StorageDurabilityMode.Durable` on memory and every target. Registration or resolution rejects incompatible settings. `CommitDurability` reports `Durable` only for write-through with all durable targets.

An editor can display its own draft straight away. Other readers see saved snapshots. In write-behind, display **In memory** or **Saving** after the local save. Display **Saved to disk** only after a successful flush to durable stores. A subscription callback tells you that a change was accepted at its source. Use the explicit completion signal for persistence.

## Register a repository

For disposable data, registration needs only a stored interface and a unique key.

```csharp
services.AddMemoryRepository<ICartItem>("shopping-cart");
```

Use `GetInterfaceDbRepository<ICartItem>("shopping-cart")`, keyed constructor injection or `GetRequiredKeyedService<IRepository<ICartItem>>("shopping-cart")`. The application keeps depending on `IRepository<T>`. `ContractRepositoryType.Memory` also works in `AddRepository(config)` for a memory-only store. No folder is required. The short overload uses the contract's `StorageScope` version, or `1.0.0` if that tag is absent. Use the configuration overload for a custom contract name, version or cardinality.

For persistence, register the physical provider with its own key. The example below uses an existing `[StorageScope] IOrder : IStoredContract<IOrder>` and a SegmentCore configuration with the same active version. The ordinary save and the completion check can run at different points in the UI workflow. Always observe completion and handle failures.

```csharp
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Implementation.Extensions;
using Idb.Storage.SegmentCore;
using Microsoft.Extensions.DependencyInjection;

// segmentSettings.EnvelopeDICacheKey is "orders-disk".
static void ConfigureOrders(IServiceCollection services, IDbContractConfigDto<IOrder> segmentSettings)
{
    var disk = StoragePolicy.Default with { DurabilityMode = StorageDurabilityMode.Durable };
    services.AddSegmentCoreRepository(segmentSettings, storagePolicy: disk);
    services.AddMemoryRepository<IOrder>("orders", new MemoryRepositoryOptions
    {
        Mode = MemoryWriteMode.WriteBehind,
        BackingRepositories = ["orders-disk"],
        MaximumRecords = 50_000,
        MaximumBytes = 64L * 1024 * 1024,
        MaximumPendingChanges = 1_024,
        MaximumPendingBytes = 8L * 1024 * 1024
    }, storagePolicy: StoragePolicy.Default with { RepositoryNotifications = new() });
}

static async Task SaveOrderAsync(IServiceProvider services, IOrder edit, CancellationToken token)
{
    var orders = services.GetInterfaceDbRepository<IOrder>("orders");
    var control = services.GetRequiredKeyedService<IMemoryRepositoryControl<IOrder>>("orders");
    await orders.InitializeAsync(token);
    var accepted = await orders.SaveAsync(edit, token);
    Console.WriteLine($"In memory at revision {accepted.Envelope!.RevisionTimestampUtcMicroseconds}");

    // The UI can render the accepted state before persistence finishes.
    await control.FlushAsync(token);
    Console.WriteLine("Confirmed by the configured backing store");
}
```

A call to `FlushAsync` waits for work already accepted at the captured write boundary, including all configured targets. Later edits can proceed. Cancelling the wait does not cancel a write in progress. Flushing a memory-only repository does not create a file. Inspect `control.Mode` and `control.Status` for the record count, encoded size, number of targets, pending changes and bytes, and fault state. Stop accepting new edits before the final flush. Prefer asynchronous disposal of the owning DI container.

Register File or Atlas using their usual extension methods and distinct locations. To update two stores, set `BackingRepositories = ["orders-disk", "orders-file"]`. The order determines startup and delivery order. Use equivalent, already synchronized stores or start with all of them empty.

- The registered memory repository owns all application writes to that dataset. If a provider supplied the default `IRepository<T>` for a target, the memory registration becomes the default. Explicit application defaults and unrelated repositories retain their bindings. With several independent datasets, resolve each by key.
- The initial targets are direct local File, SegmentCore and Atlas repositories. They must support the full data view, conditional writes, quiet imports, detached reads and a persistent revision floor. Use the same key semantics, contract version and authorized dataset. Give each physical store a distinct location and a single writer.
- Keep TCP, remote-first, local-first and peer synchronization on their existing paths. The memory queue has no offline journal. For edits that must survive a process restart while a server is unavailable, use the [local and remote repository](local-remote-repositories.md).
- The memory registration uses MessagePack by default. Keyed `IObjectSerializer<T>` replacements must preserve revisions. The tests also cover Protobuf and using different serializers in memory and on disk. Each store owns its encryption configuration and field context. Configure protections independently on every store that needs them.

## Speed up repeated reads of simple objects

**Preview.24.** `MemoryRepositoryOptions.ReuseScalarSnapshots` defaults to `false` for each registration.

File, SegmentCore and Atlas have a separate [local scalar template budget](configuration.md#repeated-local-reads).
Each store in a memory and backing-store pair uses its own settings.

```csharp
services.AddMemoryRepository<IOrder>(
    "orders",
    new MemoryRepositoryOptions { ReuseScalarSnapshots = true },
    storagePolicy: StoragePolicy.Default with
    {
        ObjectCacheMode = StorageObjectCacheMode.StrongObject
    });
```

This example is memory-only. For an existing write-through or write-behind repository, add the option to its current settings and keep its backing keys, limits, encryption and delivery mode.

Use this for frequently read, deterministic data objects. On the first read of a committed revision, Memory decodes the stored bytes and keeps a private template. Later reads can copy the template. Each caller gets an independent object, envelope and extension metadata buffer. Immutable strings can be shared. Editing an object or a notification leaves the stored revision unchanged until a successful save. Saving a replacement retires the previous template with its record.

- `StrongObject` keeps the template resident. It suits a frequently reused dataset with room for the decoded objects.
- `WeakObject` lets the garbage collector reclaim templates. A later read may pay for decoding again.
- `MetadataOnly` continues to decode on read. An explicit `[StorageCached]` implementation still follows its own object-cache policy. The option alone does not enable object caching.
- Choose the ordinary path for one-pass scans or when constructors, field initializers or deserialization code must run on every read. A first read can cost more than a repeat. All modes retain encoded records. `MaximumBytes` counts those payloads and does not cap the managed heap.

Eligibility is checked per registered implementation. It requires a sealed class derived directly from `object`, conventional auto-properties including `Envelope`, and scalar data such as strings, numbers, enums, GUIDs and date/time values. Nested mutable references, arrays, custom accessors, hidden state, MessagePack callbacks and custom formatters take the ordinary path. Encrypted registrations, alternate codecs and custom envelope lifecycles also keep normal decoding. The optimization is local to Memory. It changes neither the persisted format nor the point at which a save is acknowledged.

See the [timings, retained memory and limitations](memory-cache-tuning-20261223.md) before enabling this for a large dataset.

## Notifications and delivery

Enable `StoragePolicy.RepositoryNotifications` on the originating registration as above. Hold the returned subscription for the time the view is active. Await `Ready` before taking the initial snapshot.

```csharp
var events = services.GetRequiredKeyedService<IRepositoryNotifications<IOrder>>("orders");
using var subscription = events.SubscribeCreated(order =>
{
    Console.WriteLine("An order was accepted in memory");
    return ValueTask.CompletedTask;
});
await subscription.Ready;
// Keep the subscription in scope while the view needs updates.
```

Use `SubscribeChanged` and `SubscribeDeleted` for edits and removals. Each observer receives an isolated committed value. You can also [inject a local handler](repository-notifications.md#inject-a-local-handler) for a popup or view refresh. Unsubscribe by disposing the handle. A normal load does not replay existing rows as creations. The public API and internal storage callbacks are separate. `RaiseNotifications` controls physical storage callbacks.

Persistence uses an ordered internal stream of immutable changes. It is independent of optional application observers, their filters and their queue limits. It wakes on writes and is idle between changes. Each target receives its own object and the expected revision. A downstream callback cannot feed its own write or flush back into the memory source. Explicit quiet imports suppress ordinary creation notifications at each target. A direct change to a backing store outside this stream is unsupported and may leave the in-memory view stale.

## Batch delivery

Set `MaximumDeliveryBatchSize` in `MemoryRepositoryOptions` to let a compatible backing store commit several records from one `SaveManyAsync` together. The default of 1 preserves individual delivery. For example, use this configuration with an exclusively owned, already registered SegmentCore store.

```csharp
services.AddMemoryRepository<IOrder>("orders", new MemoryRepositoryOptions
{
    Mode = MemoryWriteMode.WriteBehind,
    BackingRepositories = ["orders-disk"],
    MaximumDeliveryBatchSize = 128
});
```

A 300-record save can then reach SegmentCore in windows of 128, 128 and 44. Atlas also respects its own transaction mutation limit. File and providers that lack conditional batches receive one change at a time. Deletes, quiet imports and metadata-only changes stay on their own delivery paths. Application subscriptions and revision checks still run. A single save never waits for a batch to fill.

This changes the failure boundary when enabled. A conflict in the second window leaves the first window committed. The failed transaction can be rejected as a unit. Treat an uncertain confirmation as unknown and reconcile before retrying. For example, `CompletedChangesOnTarget == 128` establishes only that the first 128 were confirmed. No transaction spans multiple backing stores. Use `FlushAsync` to wait for the full delivery boundary. Keep batches within each target's byte and transaction limits.

### Grouping separate queued saves

Use this option when a burst of separate `SaveAsync` calls should share durable
writes to one backing store. For example, a data import can accept a group
succeeding or failing together. Leave `MaximumCoalescedSaveBytes` at its default
of zero if each call needs a separate failure boundary.

```csharp
services.AddMemoryRepository<IOrder>("orders", new MemoryRepositoryOptions
{
    Mode = MemoryWriteMode.WriteBehind,
    BackingRepositories = ["orders-disk"],
    MaximumDeliveryBatchSize = 128,
    MaximumCoalescedSaveBytes = 1024 * 1024
});
```

The worker takes only saves already published in queue order. It never waits to
fill the group. The example allows up to 128 saves and 1 MiB of pending key and
snapshot bytes. The worker also observes the target's count limit and reserves
half its transaction byte budget for encoding and metadata. The backing store
still checks the final transaction size. The existing pending limits apply to
the entire queue, including work in flight.

- Use `WriteBehind` with a batch size above one. Titan, Orion, SegmentCore and
  Atlas support conditional groups. File, multiple targets and targets without
  the capability keep separate delivery.
- A repeated physical key, a different notification origin, a call to
  `SaveManyAsync`, a delete, a metadata change or a quiet import ends a group.
  Revision checks and ordinary notifications still apply.
- `FlushAsync` waits through the last save accepted when it was called. Later
  saves cannot join that group or change the earlier flush result. Canceling a
  wait leaves the accepted writes queued.
- A failed group stops delivery. The failed and later changes stay pending.
  Check the backing store after an uncertain acknowledgement. The worker never
  automatically replays those changes.

## Initialization, failures and limits

On first initialization, memory loads a private copy of the first target. It compares every other target by physical key, concrete implementation, value, version, revision and extension metadata. Initialization also reads persistent revision reservations so deleting the last record and moving the clock backwards cannot reuse an older revision. A mismatch, partial dataset or capacity error prevents publication of the staged copy. Correct the issue and open a new registration. Loading never seeds or overwrites a different backing store.

A failure after delivery begins can leave a **partially committed** set of targets or batch. Multiple stores do not form a distributed transaction. `MemoryPersistenceException` identifies the failing `Target`, `CompletedTargets`, `CompletedChangesOnTarget` and whether memory already accepted the edit. A failed call may have committed at the failing target too. The provider stops further writes and avoids automatic replay.

1. Pause writers. Observe `FlushAsync` and record the failure without logging sensitive values. Shutdown surfaces an unobserved persistence failure and releases the backing stores.
2. In write-behind, accepted memory records remain readable until disposal. Preserve necessary edits through a trusted recovery workflow before closing. In write-through, reads stop after uncertain delivery. An unavailable snapshot prevents Studio cache reuse.
3. Check the actual target records and revisions, including deletions. Reconcile under exclusive ownership from the intended authoritative data. Do not retry the batch blindly. Reopen only when the copies agree.

| Option | Default | What it bounds |
| --- | --- | --- |
| `MaximumRecords` | 1,000,000 | Live records in the memory repository |
| `MaximumBytes` | 512 MiB | Encoded record payloads |
| `MaximumDeliveryBatchSize` | 1 | Maximum records per compatible backing transaction, from 1 to 1,024. Leave at 1 for memory only. |
| `MaximumPendingChanges` | 4,096 | Outstanding write-behind mutations, including the one being delivered |
| `MaximumPendingBytes` | 64 MiB | Outstanding encoded changes, required metadata snapshots and keys |

An over-limit operation raises `MemoryRepositoryLimitException` before publication. Handle pressure explicitly, for example by awaiting a flush or reducing the batch size. No records are evicted to admit a write. Indexes, keys, cached objects, deserialization, scans and the runtime use additional memory. Measure the actual dataset and choose smaller limits on constrained devices.

## Access, Studio and reports

A registration is a **process-local singleton**. Anyone with unrestricted in-process access to that registration can read its dataset. Keep different accounts or tenants in independently authorized stores. A DI key identifies a registration and grants no permission by itself. Never load an unrestricted server dataset into a user's cache. Use the host's validated [access scope](repository-access.md) on every operation. Keep runtime memory inside that trust boundary. Payload encryption still allows authorized code to materialize values.

[Studio](studio.md) shows **Local · Memory** and the host's write mode on the enrolled interface card. In the Stationery shop sample select `ICartItem`. Its three lines reference `IProduct` in Atlas. Grouping by name and summing quantity yields six items. The administrator sees only what the host authorized. Studio cannot change persistence settings.

[Record pages and grouped totals](cache-and-groups.md) have separate budgets. The Memory provider can supply a complete report scan without warming its optional object cache. Reusable results require both a valid host generation covering permissions and the memory repository's own snapshot. A successful edit changes this snapshot. During publication or after a fault it is unavailable. Automatic [relationships](relationships.md) use the memory owner once and avoid double-counting backing copies.

Perform contract migrations and key rotation on the persistent providers under exclusive ownership, then rebuild the memory view. A memory registration does not supply its own retained history, rollback anchor or online key rotation. Configure retained editing and durable recovery on a provider that supports the required feature.

## Verification

The [read isolation tests](../InterfaceDb.Tests/MemoryRepositoryTests.HotReads.cs) cover both retention modes, concurrent edits, conditional metadata, notification isolation, custom conflict handling, encryption and serializer fallbacks.

The [two-client tests](../tests/InterfaceDB.Transport.Repositories.Tests/MemoryCacheCompositionTests.cs) verify that clients in the same account receive changes, another account can keep a different value under the same key, and a changed identity cannot use the previous account's cached keys or indexed matches. The [delivery window tests](../InterfaceDb.Tests/MemoryRepositoryTests.DeliveryWindows.cs) check ordered delivery, conflicts and encrypted values. The [Atlas tests](../tests/InterfaceDB.Storage.Atlas.Tests/Regression/AtlasCoreProviderTests.MemoryDelivery.cs) check conditional delivery to that provider.

The [provider tests](../InterfaceDb.Tests/MemoryRepositoryTests.cs) cover normal reads, edits, deletes and reopening. The [delivery tests](../InterfaceDb.Tests/MemoryRepositoryTests.Delivery.cs) hold a backing acknowledgement open to test pending writes and cancellation. The [policy tests](../InterfaceDb.Tests/MemoryRepositoryTests.Policy.cs) cover encryption, dependency injection, notification loops and rejected writes.

During local verification on Windows, an independent application used packages built from this source. Eight writers created 256 orders, changed all 256 and deleted 64 through Memory with File and SegmentCore attached. The same test ran again with Atlas attached as a third target. In both write-through and write-behind the application received one notification per mutation on Memory. Every repository reopened with the same 192 orders, values, physical keys and revisions. A separate run of 1,000 mixed mutations per mode rejected all 229 additional stale edits and deletes in each mode.

In a process-exit check with durable SegmentCore, the application saved a value of 1 and changed it to 2. It exited without disposing the repository. Write-through and write-behind followed by `FlushAsync` both reopened at 2. Holding the first storage acknowledgement open kept the second write in the queue. In that case memory had already returned 2 and the store reopened at 1. This check covers process exit only. It does not simulate a power cut.

## Local measurements

The [23 December comparison](memory-cache-comparison-20261223.md) covers memory-only operation, both delivery policies, indexed results, notifications, TCP, active account checks and restarts. The [standalone runner](../StorageBenchmarks.Memory/README.md) explains how to reproduce these cases. The figures below predate optional batch delivery.

Measured on Windows with .NET 10 in Release, 17 December 2026. The [test workload](../InterfaceDb.Tests/MemoryRepositoryTests.Measurements.cs) ran two warm-up rounds followed by five rotating measured rounds. Each cell is a median across the five rounds. Each round submitted 200 individual saves with a unique indexed code, amount and two tags. After delivery the test performed 2,000 exact indexed lookups per mode, then verified the backing keys, revisions and stored values. The timer for lookups is separate from validation. SegmentCore used its durable portable policy. There were no application subscribers, TCP calls or UI rendering in this measurement.

| Repository | All 200 saves returned | Elapsed through confirmation | Pending when saves returned | Median save | p95 save | Mean indexed lookup |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Direct SegmentCore | 652.694 ms | 652.695 ms | 0 | 3,164.2 µs | 3,300.8 µs | 10.18 µs |
| Memory only | 0.642 ms | No backing store | 0 | 2.8 µs | 4.3 µs | 4.75 µs |
| Write through | 672.897 ms | 672.907 ms | 0 | 3,166.8 µs | 3,493.8 µs | 5.69 µs |
| Write behind | 0.690 ms | 657.879 ms | 200 | 3.0 µs | 5.2 µs | 5.34 µs |

Write-behind returned early while **all 200 records were still pending**. Total durable work took about as long as direct SegmentCore. Write-through added about 3% in this run. A separate test holds the first backing acknowledgement open, saves a second edit to the same key and verifies both revisions arrive in order. These figures describe a short burst on this machine. They do not establish sustained throughput or power-loss behavior.

A separate memory-only check saved 20,000 indexed records and checked each logical key. The encoded records occupied 4.49 MB including the warm-up row. The median managed heap increase after forced collections was 31.8 MB in the initial implementation, 28.0 MB with a compact single-key index, and 26.7 MB after reusing the catalog revision. These estimates use decimal MB and three measured rounds after one warm-up. They exclude native allocations and do not measure peak working set.

To reproduce from the repository root, set the opt-in flag on the test process and run the two measurements. Ordinary test runs use a smaller correctness workload with no performance threshold.

```powershell
dotnet test InterfaceDb.Tests/InterfaceDb.Tests.csproj -c Release --environment IDB_MEMORY_TIMINGS=1 --filter "FullyQualifiedName~SaveAndReadWorkloadVerifies|FullyQualifiedName~MeasureMemoryFootprintAndRecheck" --logger "console;verbosity=detailed"
```
