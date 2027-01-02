<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Cache policies and grouped reports

The [Studio source preview](studio.md#add-a-cache-or-a-group) adds two optional functions to an enrolled interface. **Add cache** holds approved pages for the Data view. **Add group** calculates a report. Its separate **Report cache** holds the results. Both are off by default. Neither requires a new database or a change to a stored contract.

Choose a [Memory repository](memory-repository.md) when the application should query, save, index and publish changes against a complete copy in RAM. The same page cache and report cache can sit above any eligible repository, including Memory. Eviction affects those temporary results only. A Memory repository retains its records until deletion or shutdown and rejects writes that exceed its limits.

See [Choose where to cache](memory-repository.md#choose-where-to-cache) to compare full resident repositories with multi-pod local-first and remote-first synchronization. Adding a Studio cache leaves the repository's acknowledgement and persistence rules unchanged.

For example, one million products in 16 categories can give a 16-row report. A viewer might also need the first 20 products. The two operations use different paths.

```text
Data    → authorized page cache → existing typed repository → provider
Report  → authorized totals cache → IGroup → complete IReportSource<T> → provider
```

The arrows show the path on a read-through miss. A hit returns an isolated copy after access and snapshot checks. A report never tries to reconstruct a dataset from the pages the viewer happened to open. A region that has cached 200 recent orders cannot calculate annual sales from those orders. Run that calculation near the complete source. If three regions hold copies of the same orders, they still represent one set of sales.

## Choose a read policy

The policy is per Studio registration. Each side has its own default and permission. A connection to the same stored interface under another alias can have different settings.

| Policy | On a hit | On a miss | Use it for |
| --- | --- | --- | --- |
| `Bypass` | Read the source | Read the source | Occasional pages, ad hoc reports and the default setup. Leaves this cache alone. |
| `ReadThrough` | Return the captured result | Load, validate and try to cache | Repeated pages or a dashboard within one known generation. |
| `CacheOnly` | Return the captured result | Show a miss without a data read | Checking availability without triggering a large query. Admission and access checks still run. |
| `Refresh` | Recompute | Load, validate and try to cache | Explicit **Refresh** or **Load from repository**. This is a one-time action, never a default. |

The cache is in host memory. An embedded local application can host it on the device. A TCP Studio viewer still makes an authenticated request on a hit. Losing or evicting a cache entry loses no committed data. Bypassing the page cache leaves the repository's ordinary `MetadataOnly`, `StrongObject` or `WeakObject` behavior intact. A reporting scan specifically avoids filling that object cache. Opening the provider can still initialize indexes and read metadata. The file system and device can cache physical reads.

The host depends on `ICache<StudioPage>`, `ICache<GroupResult>` and `IGroup`. `AddInterfaceDbStudio` registers defaults with DI. Supply replacements before calling it. The [bounded memory implementation](../Idb.Libraries/Implementation/Cache/BoundedMemoryCache.cs) uses a monotonic expiry clock, least-recently-used eviction and copies both on insertion and return. Pages have a budget of 64 entries and 1,000,000 weighted units. Totals have 128 entries and 250,000 weighted units. Units account for projected text and per-cell or per-group overhead. These are admission limits, not process-memory measurements. Oversized entries can be returned to the authorized caller without being retained. Expired entries are rejected on lookup and removed on lookup or eviction. The default lifetime is 60 seconds, configurable from 1 to 3,600 seconds per registration. The sample uses five minutes.

## Coordinate writes and access changes

Concurrent read-through misses for the same approved key share the work in one host process. The first request calculates the result. Others recheck their own authorization and generation before taking an isolated copy. A cancelled waiter cannot cancel another viewer's load. A cache-only miss returns immediately. A failed load, oversized entry or changed generation cannot supply an unverified result to the next request. Explicit refresh and bypass remain independent.

The trusted resolver must authorize the dataset on **every** request. Studio checks the caller, expiry, role, registered fields and authorized repository binding even for hits. Keys distinguish the alias, authority, caller, membership, repository instance, dataset generation and requested offset or group. Keys never need raw bearer tokens. A store replacement, membership switch, changed authorization or edited dataset must not reuse an old generation. Do not log keys, values or group labels. Memory caches are process-local and can contain sensitive authorized projections. Keep the host within the application's trust boundary.

Set `SnapshotId` to a trusted function returning a stable nonempty GUID, or null while a complete result cannot be guaranteed. A changed generation, a write in progress or a source reporting incomplete data suppresses results. The viewer shows **Data changed**. A lifetime alone cannot establish consistency. Only use a constant generation for a sealed dataset, with a fresh identifier for each replacement.

For a single-process host that coordinates every mutation, the [Studio registration example](studio.md#enable-layers-per-registration) provides one `ICacheGeneration` per writer domain. Inject that same instance into the command handler. Begin the change **before** any data or access changes can become visible.

```csharp
using Idb.Libraries.Abstractions.Services.Cache;
using Idb.Libraries.Abstractions.Services.Repository;
using Microsoft.Extensions.DependencyInjection;

public sealed class OrderWriter(
    [FromKeyedServices("orders")] IRepository<IOrder> orders,
    [FromKeyedServices("orders")] ICacheGeneration snapshots)
{
    public async ValueTask<IOrder> SaveAsync(IOrder draft, CancellationToken token)
    {
        using var change = snapshots.BeginChange();
        var committed = await orders.SaveAsync(draft, token);
        change.Complete();
        return committed;
    }
}
```

This assumes a single authorized orders repository in the handler's scope. In an account-aware host use the current authorized session's repository and corresponding generation. The [sample composition root](../samples/InterfaceDB.Studio.Sample/SampleWorkspace.cs) covers a sealed dataset. The same pattern applies around deletes, a complete transaction, a batch import or an entitlement change. Keep the change active until the authoritative outcome is established. Treat a known rejection with no side effects as complete only when the application has that guarantee.

The [in-process tracker](../Idb.Libraries/Implementation/Cache/CacheGeneration.cs) handles overlapping writers. The last confirmed writer issues a new generation. Disposing any unconfirmed change makes the tracker unavailable, including after later successful changes. Ordinary authorized repository reads and writes remain under their normal policies. Stop new mutations, reconcile unknown outcomes and verify the complete dataset before replacing the tracker and its registrations. A fresh tracker is never a way to acknowledge a failed write.

Do not use this in-process tracker alone if another process, file watcher, migration, background sync, or external identity service can change the dataset or visibility independently. Use an authoritative snapshot identifier covering those changes or leave layers disabled. A notification received after a commit cannot exclude a read during that commit. For a regional implementation, use disposable change subscriptions, reconnect from a validated checkpoint and rebuild after a gap. Avoid polling. This source preview does not deploy a regional cache or provide distributed snapshot coordination.

## Choose a write path

The viewer has no write privileges. The application chooses a provider and write policy at registration. Existing registrations keep their original `SaveAsync` guarantees. Only a [Memory repository](memory-repository.md) configured for `WriteBehind` acknowledges an in-memory edit before delivery to its configured stores.

| Application requirement | Recommended path | When to acknowledge |
| --- | --- | --- |
| Ordinary edits | Write through the repository. Await the commit, advance the generation and use the returned revision. | After the configured durable commit. Refresh on demand. |
| Temporary state | Use `MemoryOnly` for a complete working set that the application can discard. | Accepted for this process only. |
| Fast local reads with confirmed writes | Use `WriteThrough` with one or more local repositories. | All backing stores have confirmed. Durability depends on their policies. |
| Immediate edits with deferred persistence | Use `WriteBehind` when losing in-flight edits on a crash is acceptable. | Show **In memory** on save and confirm persistence only after `FlushAsync` succeeds. |
| Fast feedback with intermittent connectivity | Use [local-first composition](local-remote-repositories.md) with an account-specific durable store and pending changes. Synchronization runs in the background. | Show **Saving** for the editor's draft, **Saved on this device** after local commit, and **Synced** only with confirmation for this mutation. |
| Remote authority | Keep `RemoteFirst`. Leave outage classification, authorized local fallback and recovery to the composition. | A pending fallback write is local. A lost acknowledgement remains uncertain until reconciled. |
| Large imports | Write around the application cache. Bracket the entire import, use the configured bulk API or transaction, and skip priming the viewer cache. | Apply the repository's actual batch and partial-failure semantics. Reconcile uncertainty before enabling reuse. |

Use a private draft for immediate UI feedback. Other readers keep seeing committed values. Retain conflicts, failures and uncertain outcomes as distinct states. Avoid treating a successful socket connection or an unrelated notification as confirmation of a particular edit. `SaveManyAsync` alone does not guarantee atomicity across all providers. Native repository caching, revision checks, encryption, transactions, subscriptions and durability rules still apply.

**Measured limitation.** A local-first save to an unrelated key can wait while synchronization holds the composition gate. The test below delayed the first response after the server committed. This is a reason to measure a narrower critical section with durable mutation identities, revision revalidation and recovery tests. Releasing the gate without those protections risks overwriting a newer edit. No acknowledgement rule has been weakened.

## Define a group

`IGroup` is the calculation interface. A report needs a dimension such as `Status`, an operation and, except for count, a numeric measure such as `Total`. One repository is sufficient. `StreamingGroup` processes authorized `GroupInput` values in a single pass. It retains one accumulator per group plus a grand total. The provider can still allocate buffers and materialize each stored object.

- **Count** counts records. **Sum**, **Average**, **Minimum** and **Maximum** ignore missing measures and return null when there are no numeric values. The overall average uses all numeric observations. It does not average the displayed group averages.
- Group labels use ordinal comparison. Null and empty strings remain distinct. Dates are exact values using round-trip formatting. No automatic month, currency or time-zone conversion occurs. Do not sum mixed currencies without a conversion rule.
- Enroll at most 64 dimensions and 64 measures. Only approved top-level scalar fields can be dimensions. Measures must be integral or decimal. Excluded and encrypted fields cannot be selected. Whole-record encryption and claim-field restrictions remain design-only in Studio.
- Default limits are 10,000 input records and 100 groups. Hosts may set up to 1,000,000 records and 1,000 groups. Labels are limited to 512 characters. A limit or decimal overflow yields no partial report. Transport response limits still apply.
- The authorized host must supply a complete `IReportSource<T>`. A provider without that capability cannot be grouped in Studio. The File reader refuses pending lazy migrations. The File, SegmentCore and Atlas paths use their own committed deserialization and encryption handling.
- Independent result caching requires a local `IRepositoryReadProfile` with `SupportsDetachedReads`. TCP, local-first, remote-first and peer-managed readers must retain their own per-read checks. Enable the feature on the host's authorized local repository instead. The host role alone never grants access to all partitions.

A linked source needs a complete, consistently authorized set of inputs and an explicit counting rule. A single order split into two deliveries must contribute only once to order sales. Use [local analytics](analytics.md) to maintain named reports on one indexed repository. Cross-store reports remain on the [roadmap](roadmaps.md#checks-for-the-first-report).

### When a value is missing

Suppose three orders have amounts of R100, R0 and `null`. All three orders exist. The **record count is 3**, the **sum is R100** and the **average is R50**. Zero is a recorded amount and belongs in the average. The order with no amount contributes only to the record count.

| What happened | What the report can say |
| --- | --- |
| The authorized source is complete and contains no orders | The count is 0. The numeric total is `null`. |
| Three orders exist and all three amounts are missing | The count is 3. Sum, average, minimum and maximum are `null`. |
| An order has no country | The order belongs to the group with a null label. An empty string is a different label. |
| A cached order is gone | Read from the authorized source. An expired cache entry says nothing about whether the order still exists. |
| The source cannot confirm a complete read | Do not display a partial count or total as current. A missing record and a missing amount require different handling. |

`IGroup` calculates over the stream it receives. The caller must ensure that the stream is complete and authorized. See [index recovery](indexes.md#is-an-empty-cache-entry-a-deletion) and the [local report behavior](analytics.md#when-do-totals-change).

## Reproduce the checks

Run the following in PowerShell from the source checkout with a .NET 10 SDK. Use a dedicated scratch directory for the test process. The default suite uses smaller correctness cases. These opt-in settings add measurements with assertions and print CSV to the test output.

```powershell
$env:IDB_CACHE_TIMINGS = '1'
dotnet test tests/InterfaceDB.Studio.Tests -c Release --filter 'FullyQualifiedName~Sample_ReportUsesEveryPage' --logger 'console;verbosity=detailed'
dotnet test tests/InterfaceDB.Transport.Repositories.Tests -c Release --filter 'FullyQualifiedName~LocalFirst_SlowAcknowledgement' --logger 'console;verbosity=detailed'
Remove-Item Env:IDB_CACHE_TIMINGS

$env:IDB_REPORT_ROWS = '1000000'
dotnet test tests/InterfaceDB.Studio.Tests -c Release --filter 'FullyQualifiedName~GroupedProducts' --logger 'console;verbosity=detailed'
Remove-Item Env:IDB_REPORT_ROWS
```

The Windows confirmation run used a local .NET 10 Release build. Across 100 measured reads of the 45-order sample, a 20-row page took 1.04 ms at the median and its memory hit took 0.023 ms. The one-million-product report used independently calculated counts and sums for 16 categories. Seven measured scans followed a warm-up after reopening the stores.

| Source | Products | Median calculation | Median hit |
| --- | ---: | ---: | ---: |
| SegmentCore | 100,000 | 214.08 ms | 0.0470 ms |
| Atlas | 100,000 | 157.91 ms | 0.0535 ms |
| SegmentCore | 1,000,000 | 2,237.95 ms | 0.0509 ms |
| Atlas | 1,000,000 | 1,555.40 ms | 0.0433 ms |

Every group matched the expected result. These are in-process host measurements with no simultaneous writers. They exclude rendering and network latency. Full recalculation still materializes the records. At one million products the median cumulative managed allocations across the process were about 768 MB for SegmentCore and 608 MB for Atlas, including verification. The figures measure allocated bytes over time, not peak memory. Keeping just the totals avoids repeating that work on a hit.

In a separate authenticated loopback TCP test, a second local save took about 3.3 ms at the median without a competing sync and 108 ms with the first response held for 100 ms. None of the 20 measured second saves finished before the response was released. Both edits arrived with the expected values and number of commits. These observations characterize one machine and workload. They are not service-level guarantees.
