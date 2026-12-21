# Memory repository

**Available from preview.21.** Reference `InterfaceDB` for `AddMemoryRepository`. NuGet restores `InterfaceDB.Storage.Memory` automatically. Use matching versions for any selected backing stores.

Use Memory when the complete authorized working set fits in RAM and the application needs normal `IRepository<T>` behavior. The same repository supports typed reads and writes, indexes, relationships, optimistic revisions, disposable notifications and reporting. Each registration has its own records and lifetime.

For example, an application can keep a shopping cart in memory and store orders in SegmentCore. It can also keep the entire orders repository in memory and forward changes to SegmentCore. Pick one configuration per dataset.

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
| `MaximumPendingChanges` | 4,096 | Outstanding write-behind mutations, including the one being delivered |
| `MaximumPendingBytes` | 64 MiB | Outstanding encoded changes, required metadata snapshots and keys |

An over-limit operation raises `MemoryRepositoryLimitException` before publication. Handle pressure explicitly, for example by awaiting a flush or reducing the batch size. No records are evicted to admit a write. Indexes, keys, cached objects, deserialization, scans and the runtime use additional memory. Measure the actual dataset and choose smaller limits on constrained devices.

## Access, Studio and reports

A registration is a **process-local singleton**. Anyone with unrestricted in-process access to that registration can read its dataset. Keep different accounts or tenants in independently authorized stores. A DI key identifies a registration and grants no permission by itself. Never load an unrestricted server dataset into a user's cache. Use the host's validated [access scope](repository-access.md) on every operation. Keep runtime memory inside that trust boundary. Payload encryption still allows authorized code to materialize values.

[Studio](studio.md) shows **Local · Memory** and the host's write mode on the enrolled interface card. In the Stationery shop sample select `ICartItem`. Its three lines reference `IProduct` in Atlas. Grouping by name and summing quantity yields six items. The administrator sees only what the host authorized. Studio cannot change persistence settings.

[Record pages and grouped totals](cache-and-groups.md) have separate budgets. The Memory provider can supply a complete report scan without warming its optional object cache. Reusable results require both a valid host generation covering permissions and the memory repository's own snapshot. A successful edit changes this snapshot. During publication or after a fault it is unavailable. Automatic [relationships](relationships.md) use the memory owner once and avoid double-counting backing copies.

Perform contract migrations and key rotation on the persistent providers under exclusive ownership, then rebuild the memory view. A memory registration does not supply its own retained history, rollback anchor or online key rotation. Configure retained editing and durable recovery on a provider that supports the required feature.

## Verification

The [provider tests](../InterfaceDb.Tests/MemoryRepositoryTests.cs) cover normal reads, edits, deletes and reopening. The [delivery tests](../InterfaceDb.Tests/MemoryRepositoryTests.Delivery.cs) hold a backing acknowledgement open to test pending writes and cancellation. The [policy tests](../InterfaceDb.Tests/MemoryRepositoryTests.Policy.cs) cover encryption, dependency injection, notification loops and rejected writes.

During local verification on Windows, an independent application used packages built from this source. Eight writers created 256 orders, changed all 256 and deleted 64 through Memory with File and SegmentCore attached. The same test ran again with Atlas attached as a third target. In both write-through and write-behind the application received one notification per mutation on Memory. Every repository reopened with the same 192 orders, values, physical keys and revisions. A separate run of 1,000 mixed mutations per mode rejected all 229 additional stale edits and deletes in each mode.

In a process-exit check with durable SegmentCore, the application saved a value of 1 and changed it to 2. It exited without disposing the repository. Write-through and write-behind followed by `FlushAsync` both reopened at 2. Holding the first storage acknowledgement open kept the second write in the queue. In that case memory had already returned 2 and the store reopened at 1. This check covers process exit only. It does not simulate a power cut.

## Local measurements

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
