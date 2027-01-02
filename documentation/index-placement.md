<!--
Copyright (c) 2027 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Place an index in a dedicated repository

Use this when a local repository owns the objects and a second repository should hold only the searchable fields and a link back to each object. For example, a store can keep the score and contact details of a customer locally while a TCP store indexes the customer's display name. A match returns the current local customer. The score and contact details stay off the index host.

For ordinary searches, keep the [built-in indexes](indexes.md) on the data owner. For two independent business datasets use a [relationship](relationships.md). For faster restarts on one host configure its [catalog or checkpoint](local-search-indexes.md).

## Register and query

The source and entry repositories must have stable identities and singleton lifetimes. Use a dedicated entry store for one placement and a single trusted writer. The application owns the source. Only the placement should write to the entry store.

```csharp
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;
using System.Runtime.Serialization;

// ICustomer is an existing stored contract with a string Name property.
services.AddMemoryRepository<ICustomer>("people");
services.AddMemoryRepository<INameEntry>("names-cache");
services.AddPlacedIndex<ICustomer, INameEntry>(
    "names", "people", "names-cache",
    person => new NameEntry { Label = person.Name });

await using var provider = services.BuildServiceProvider();
await provider.InitializePlacedIndexesAsync(); // Optional, the first query can initialize lazily.
var names = provider.GetRequiredKeyedService<IPlacedIndex<ICustomer, INameEntry>>("names");
var customers = await names.SearchAsync(entry => entry.Label == "Ernie");
var hits = await names.SearchIndexesAsync(
    new MultiIndexQuery<INameEntry>().FullText(entry => entry.Label, "ernie"));

[StorageScope(VersionTag = "1.0.0")]
public interface INameEntry : IStoredContract<INameEntry>, IPlacedIndexEntry
{
    [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.FullText)]
    string Label { get; set; }
}

public sealed class NameEntry : INameEntry
{
    public string Label { get; set; } = "";
    public string SourceRecordId { get; set; } = "";
    public long SourceRevision { get; set; }
    public string IndexOwner { get; set; } = "";
    [IgnoreDataMember] public IObjectEnvelope<INameEntry>? Envelope { get; private set; }
}
```

Use the entry type's normal serializer and runtime allowlist. Map indexed entry fields directly from source properties with matching types. The registration accepts primitive values, enums, strings, decimal, GUIDs, common date/time values, nullable value types and float vectors. Use simple, side-effect-free properties. Calculated expressions, nested selectors and captured objects are unsupported. Leave the placement metadata out of the initializer. The library supplies it.

The entry contract selects the index modes and the entry repository selects the registered index providers. Use `SearchIndexesAsync` for exact, text or vector clauses. Native match details refer to the entry property names. Existing calls to `people.SearchManyAsync` continue to use the original indexes. The query planner does not redirect those calls.

## Select a location

Pass `IndexPlacementOptions` as the final argument to `AddPlacedIndex`. The source must expose isolated committed reads, physical batch reads and local publication, as provided by Memory, SegmentCore and Atlas. The destination must match the requested location.

| Location | Destination and behavior |
| --- | --- |
| `LocalMemory` (default) | A named memory repository. Its entries are recreated when needed. |
| `LocalPersistent` | A named persistent repository with commit publication, such as SegmentCore or Atlas. The entry store owns its own restart catalog. |
| `Remote` | A fixed, authorized TCP repository with `UseServerSearch = true`. Enable server search on the host alias. Supported scalar searches can narrow results there. The normal TCP fallback may read authorized entry rows locally when host execution is unavailable. |
| `Synchronized` | A dedicated TCP repository with `UseServerSearch = false`, `UseChangeTrackingForSearches = true`, metadata-only caching and a serializer supporting retained index values. The client maintains its searchable view using the store change feed. |

Both TCP modes require a complete change feed with a stable authorized view. The transferred records include selected fields and placement metadata. Text, vector and unsupported scalar operations can execute on the client under the existing [TCP rules](tcp-repository.md#server-side-search). Choose a different configuration if remote-only execution is mandatory.

## Choose when to update the index

Set `Consistency` on each placement. The location determines where the fields are stored. The consistency setting determines what must succeed before the source can accept a save or delete.

| Setting | What the application can expect | Best fit |
| --- | --- | --- |
| `Validated` (default) | Source writes proceed independently. The next index search or explicit synchronization checks and refreshes the destination. | Occasional searches and existing registrations. |
| `Transactional` | Every required private index must accept a change before the owner commits. A rejected change leaves the source untouched. A slow or unreachable destination can delay or prevent a write. | A missing index update must prevent the source write. |
| `Eventual` | The owner can commit while the target is offline. Background delivery retries when needed. A search still needs a verified result and can fail during an outage. | Local work must continue while a destination is unavailable. |

For example, replace the placement registration above with the following. Use a dedicated, writable, absolute directory on durable local storage for each transactional or eventual index. Keep it with the same source across restarts. Here `applicationData` is the application's absolute data directory.

```csharp
services.AddPlacedIndex<ICustomer, INameEntry>(
    "names", "people", "names-cache",
    person => new NameEntry { Label = person.Name },
    new IndexPlacementOptions
    {
        Location = IndexLocation.LocalMemory,
        Consistency = IndexConsistency.Transactional,
        JournalDirectory = Path.Combine(applicationData, "names-delivery"),
        Startup = IndexStartupStrategy.ValidateAndRepair
    });
```

Use a supported local source with a dedicated private destination. An in-memory store still loses its contents on restart. For a TCP destination, select `Remote` or `Synchronized` and meet the host requirements above. Configure coordination at the local owner. A File repository, replica wrapper or TCP client cannot own a coordinated placement. Transactional mappings require fields available during the write. Choose another mode for a compressed mapped field.

Keep **all direct access to the entry repository private**, including subscriptions. Direct readers can observe work that the source later refuses. The application guarantee applies through `IPlacedIndex`. Independent business repositories and remote hosts retain separate transaction boundaries. See [transaction management](transaction-management.md) for deletion and rollback examples.

When one placed index feeds another, declare the prerequisite in `DependsOn`. A transactional child needs a transactional parent. By default required indexes on a source prepare sequentially. To customize their order, register an `IIndexTransactionStrategy` through DI, optionally keyed by the source repository name. Its `Plan` must include each required name exactly once. Groups run in order and indexes in the same group may run concurrently. Only group independent destinations. An invalid plan is rejected.

## Startup and dependency order

```csharp
var options = new IndexPlacementOptions
{
    Location = IndexLocation.LocalPersistent,
    Startup = IndexStartupStrategy.ValidateAndRepair,
    DependsOn = ["names"],  // On a second index that depends on the registered "names" placement
    MaximumEntries = 100_000,
    MaximumResults = 10_000
};
```

Startup checks the graph for duplicate names or destinations, missing dependencies and cycles. Declare a direct dependency when the source is another placement's destination. Eager startup visits prerequisites first. Lazy searches refresh only reachable dependencies, once per request. Each placement opens its source before examining the destination. An unavailable prerequisite stops the dependent operation.

Choose `ValidateAndRepair` to correct missing, outdated and orphaned entries. `Rebuild` recreates the entries on first use. A placement configured for `ReplayChanges` can require full validation on restart. Explicit settings take priority over a named `IIndexStartupPolicy`, then a global policy. The fallback is validation. [IDB011](local-search-indexes.md#choose-a-recovery-strategy) warns when a persistent location has no explicit startup choice.

## Stale entries and failures

* A successful delete removes the corresponding match. After an interruption, call `await names.SynchronizeAsync()` to confirm the index is ready. `IndexRefresh` reports full validation, source rows examined, saves and deletes.
* [Self-healing](indexes.md#what-happens-to-a-stale-match) gives a recoverable mismatch one automatic retry before returning results. This also applies to explicit synchronization. If a writer is still active or the index changes again, you may receive `IndexChangedException`. Retry the entire operation with a limit. A failed verification never means the result set is empty.
* If a destination accepted a change that the source later refused, the next successful verification restores the committed view. After an uncertain source commit, check the source before retrying the write.
* An unavailable destination, denied access or an exceeded quota can prevent verification. Check access, connectivity and limits. A full destination, duplicate entries or foreign records require attention. Results are never silently truncated.
* Public notifications may be off. After restart, activate the source to resume pending background delivery. Call `InitializePlacedIndexesAsync()` to check all destinations before accepting requests.

## Privacy

A placed index copies searchable values. Use a dedicated, trusted data boundary with the same permission to process those values. The source must permit whole-object reads. When using a [query policy](query-access.md), mapped filters and search operations are authorized against the original property names and checked again by the entry repository. A derived name cannot grant the caller permission to search the original field.

Do not use placements for per-caller partitions, encrypted fields, scoped credentials, record synchronization or projected TCP views. The implementation rejects declared access-scoped and encrypted contracts, encrypted source fields and incompatible TCP configurations. Keep the destination private even for unscoped data. To join independently authorized or user-scoped datasets use [authorized relationships](relationships.md#access-and-encryption).

## Time and space

An index over more fields costs more to update. For B changed objects and W transactional indexes, a batch requires work for up to B × W projections, plus the cost of writing the destinations. Parallel preparation can reduce waiting time and increase peak memory. A TCP destination adds network latency. Local writes without placed indexes have no remote coordination cost.

The first check after an interruption can examine the entire source and destination. Allow space for both inventories. Use `MaximumEntries` to limit the number of records and `MaximumResults` to bound search results.

Set repository and transport byte limits separately. A record count alone cannot bound the size of an individual object.
