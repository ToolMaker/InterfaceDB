<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Choosing and configuring indexes

In the current source, every property used inside a repository filter must be indexed. [Filter the resulting stream locally](indexed-filters.md) for other properties. The published preview.24 API predates this check.

An index helps InterfaceDB find candidate record IDs before it loads complete objects. Start with the properties that appear in frequent, selective searches. Keep the database as the source of truth. An index can be rebuilt from its records.

For a first setup, add `[SearchIndex]` to the contract, call `SearchManyAsync` and check the plan. File, Memory, SegmentCore and Atlas support the same declarations. For TCP, also enable search on the host alias. You can change the lookup algorithm, the in-memory repository or the restart policy separately.

Use [typed text and vector queries](storage-text-search.md) to combine whole words, nearest neighbours and exact hits on one property. The operation returns one object with its match evidence. `All` still selects the five scalar modes.

## Pick the right lookup

| What the caller knows | Where to start |
| --- | --- |
| The physical ID of one record on a TCP repository | `ITcpRecordReader<TContract>.GetByRecordIdAsync`. The host still checks access. |
| A business key created by the configured `FileNameFactory` | `QueryFirstByStorageKeyAsync` or `QueryManyByStorageKeyAsync`. A logical key can name several records. |
| Values such as a name, a price or a date | `SearchFirstAsync` or `SearchManyAsync` with an expression and property indexes. |
| A relationship between repositories | A [relationship](relationships.md) declared by attribute or DI. For TCP or composed endpoints, explicitly authorize [bounded snapshots](relationships.md#link-a-tcp-or-composed-repository). |
| A secondary index in its own repository | Register a [placed index](index-placement.md) over a narrow projection of a local source. |
| A helper that needs the entire row or an unindexed field | Apply `.Where(helper)` to the returned stream. Use `QueryManyAsync(static _ => true)` only when you intend to request every visible row. |

## Choose modes per property

This is the contract from [Getting Started](getting-started.md). The same repository can hold students, employees and senior citizens. They share the contract indexes.

```csharp
using InterfaceDB.Contracts;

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

| Mode | Example filter | When to pay for it |
| --- | --- | --- |
| `Exact` | `p.Role == "Student"` | Equality, especially when few records match. The managed provider maps values to their record IDs. |
| `Range` | `p.Age >= 18 && p.Age < 25` | Ordered bounds. The planner can combine lower and upper bounds on one property. |
| `Prefix` | `p.Name.StartsWith("Ja", StringComparison.Ordinal)` | Leading text. The managed provider uses a RadixForge prefix index. |
| `Suffix` | `p.Name.EndsWith("ne", StringComparison.Ordinal)` | Trailing text, such as a file extension. A second radix index uses the reverse direction. |
| `Contains` | `p.Name.Contains("an", StringComparison.Ordinal)` | Frequent substring searches. Add `Contains` to `Name` above to index these. Budget for additional text fragments and rechecking candidates. |
| `FullText` | `.FullText(p => p.Description, "gaming lap*")` | Whole words and word prefixes. Use [word matching](storage-text-search.md#words-and-filters) for tokenized text. |
| `Vector` | `.Vector(p => p.Description, "portable computer", nearest: 10)` | Nearest eligible values from [a versioned model](storage-text-search.md#register-an-embedding-model). |

The last two rows show clauses on `MultiIndexQuery<T>` from [the catalogue example](guide/source-catalogue.md). The first five are scalar predicates. For an interactive list, use [`QueryPageAsync`](query-pages.md) with `SimilarTo` or `FullText` inside the expression.

A plain `[SearchIndex]` selects defaults by type. An explicit combination **replaces** those defaults. For example, `[SearchIndex(SearchIndexMode.Suffix)]` alone loses the dedicated prefix and exact paths. Use `|` to keep the modes you need. `All` selects the applicable scalar modes. Add `FullText` and `Vector` explicitly when needed.

| Value type, including nullable variants | Default modes |
| --- | --- |
| `string` | Exact and prefix |
| `bool`, enum, `Guid` | Exact |
| Integer and floating-point numbers, `decimal`, `char`, `DateTime`, `DateTimeOffset`, `TimeSpan` | Exact and range |

- An ordinary property has no search index until selected. Put `[SearchIndex]` on the whole interface or class to include eligible members with their type defaults. Override individual members with explicit modes or exclude them with `[NotSearchIndexed]`. Prefer a small explicit set for write-heavy stores.
- For local searches, explicitly mark a complex parent member to discover its eligible scalar children. Collections are not flattened. Use direct, readable contract properties for portable TCP filters. Put a concrete-only index on the implementation when searching that implementation locally.
- `[EncryptedStorageField]` members are skipped by type-wide discovery. To index one deliberately, set `AllowSearchIndex = true` on the field attribute and declare the index on that property. Review [the exposure warning and encrypted catalog rules](storage-text-search.md#search-protected-fields-deliberately). A `[StorageAccessClaim]` criterion requires a string and includes an exact index. It cannot be excluded or field-encrypted. [Access policy](data-access-policies.md) still determines which records a caller may see.
- Preserve the intended text semantics. Use ordinal comparisons for ordinal data. One-argument `StartsWith` and `EndsWith` are culture-sensitive. Switching them to ordinal can change the answer. The planner can scan or recheck values to preserve the requested comparison.

## Check what a search can do

[Control query access](query-access.md) when callers have different search rights. The policy covers filters, ordering and search branches. Opt into `IPropertyAccessPolicy` to control reads and joins. Restrict private values in the server record view as well.

With the initialized `people` repository and DI provider from Getting Started, use the database's `EnvelopeDICacheKey` to select the local index manager.

```csharp
using InterfaceDB.Engine.Indexes;
using Microsoft.Extensions.DependencyInjection;

var indexes = provider.GetRequiredKeyedService<IIndexManager<IPerson>>("People");
var plan = indexes.ExplainSearch(p => p.Name.EndsWith("ne", StringComparison.Ordinal));
Console.WriteLine(plan.PlanText);
Console.WriteLine($"Uses indexes = {plan.UsesIndexes}");

await foreach (var match in people.SearchManyAsync(
    p => p.Name.EndsWith("ne", StringComparison.Ordinal)))
{
    Console.WriteLine(match.Name);
}
```

With the three sample records the suffix plan estimates one candidate and the query returns Jane. An estimate describes a plan. Measure the actual result count, elapsed time and memory for your data. A local plan cannot tell you which work a remote host performed.

Use `people.QueryManyAsync(p => p.Age >= 18).Where(IsEligible)` to check eligible adults on the client. For `Age >= 18 || IsEligible(person)`, using age alone would lose younger eligible people. Apply the complete condition locally to a broad enough response. Broad ranges can also be cheaper to scan. [Query planning](query-planning.md) explains estimates, residual predicates and fallbacks.

## Change an index on an existing store

Suppose people can already find Jane by typing `Ja`. Later, they also want to search for the end of a name or a fragment in the middle. Keep the same `Name` property, its data type, the storage keys and the serializer. Change just its attribute.

```csharp
[SearchIndex(SearchIndexMode.Exact | SearchIndexMode.Prefix |
             SearchIndexMode.Suffix | SearchIndexMode.Contains)]
string Name { get; set; }
```

For the embedded example, close the old provider, rebuild the application and initialize the same store with the updated contract. Give the first open time to rebuild any incompatible catalog. Use `ExplainSearch` and compare the returned IDs with a scan. To drop a costly mode, repeat the process with the smaller set of modes. No record resave is needed for this change.

We tested all four steps on File, SegmentCore and Atlas with the three people from Getting Started. Each step used a new process. All three physical IDs and revisions stayed the same on each provider. Both searches returned Jane throughout. The starting declaration here deliberately uses `[SearchIndex]` on `Name`. The earlier Getting Started example already includes `Suffix`.

| `Name` declaration on open | Ordinal `EndsWith("ne")` | Ordinal `Contains("ane")` |
| --- | --- | --- |
| Default `[SearchIndex]` | Scan | Scan |
| Add suffix and contains as shown above | Indexed | Indexed |
| Reopen with all four modes | Indexed | Indexed |
| Return to `[SearchIndex]` | Scan | Scan |

Exact and prefix plans remained indexed throughout. These results describe this embedded example. The planner may choose a scan for other data. [TCP search](tcp-repository.md#server-side-search) has its own planning rules. Deploy compatible declarations on the client and host, and check the host's approved fields. If a saved projection changes, follow the [dataset version rules](local-search-indexes.md#when-tcp-can-reuse-an-index). For changes to stored fields, keys or meaning, review [contract migrations](migrations.md) separately.

## When a transaction updates indexes

After a successful typed repository write, new searches on that endpoint can use the new values. A pending delete leaves the old match available to other readers until commit. A rollback preserves it. Public notifications are optional. See [transaction management](transaction-management.md) for an example and what to do if a connection drops.

| Write path | Search behavior |
| --- | --- |
| Memory | Local searches reflect committed changes. Delivery to a backing store follows the chosen write policy. |
| SegmentCore, Atlas, Titan, Orion and their resident variants | A completed typed save updates local searches. Readers may still see the previous committed data while the write is in progress. |
| File | Each successful operation takes effect independently. External changes require the configured watcher or a reload. |
| TCP | The host and client use confirmed changes. Check the stored outcome before repeating a write after a lost acknowledgement. |
| Local-first, remote-first and peer replication | Each endpoint updates its own index on commit. The other endpoint may show earlier values until synchronization. |
| [Placed indexes](index-placement.md#choose-when-to-update-the-index) | Choose validation on use, required acceptance before commit or background delivery. |

A search overlapping a write may wait, retry or use an authorized scan. A ranked search that needs an unavailable index can fail until recovery. A streaming query does not guarantee a frozen view for the lifetime of the enumeration.

**Direct storage maintenance** requires exclusive ownership of the built-in disk stores. Close the typed provider before opening the same store directly. Afterwards, reopen the repository and validate its search indexes, even if the record count stayed the same. Direct storage operations bypass typed repository coordination.

## What happens to a stale match?

**Self-healing is on by default.** Suppose an index still lists an order that has been deleted. A normal indexed search skips the missing order. When InterfaceDB can verify the deletion against the owning store, it also removes the stale entry. If the order still exists but its indexed values have changed, a rejected predicate can trigger a refresh from the committed order. A filter rejection alone is insufficient evidence. The local store must supply an isolated, committed view. An unsaved edit in a shared cache cannot drive a repair.

| Where the discrepancy appears | What the caller sees |
| --- | --- |
| Ordinary indexed search | Only matching records. Healthy reads need no extra storage lookup. |
| Ranked search or a new page | When a missing hit can be repaired before delivery, selection runs again once so the next eligible hit can take its place. |
| [Linked repositories](relationships.md#consistency-cost-and-limits) | The engine discards the inconsistent attempt and rechecks the link. Deleting a customer leaves its orders intact. |
| [Separately stored index](index-placement.md#stale-entries-and-failures) | A recoverable mismatch triggers one refresh and verification. A busy or unavailable store can still require a later retry. |
| Retained TCP search | A verified missing or newer record can trigger one rebuild in the authorized scope before delivery begins. A client may need one extra request per missing key to confirm the deletion. |

An access denial, timeout or storage failure never proves deletion. If a consistent result cannot be confirmed, the query can still report an error. A repair never silently restarts a partly delivered result or changes the meaning of an existing bookmark. If a [continuation is stale](query-pages.md), start a new search.

**A missing entry is different.** If an order never appears among the candidates, the query has no reference to check. Keep change delivery and [startup validation or replay](local-search-indexes.md#choose-a-recovery-strategy) in place. Normal reads do not scan the store looking for omissions.

### Is an empty cache entry a deletion?

No. A weak reference lets the runtime reclaim an object when nothing else keeps it alive. A failed `TryGetTarget` means the cached object is unavailable. The order may still be in storage. InterfaceDB can read it again when needed. A cache miss alone must never remove an index entry or change a report.

Suppose an order for R100 points to a customer who was deleted. A query for matching order/customer pairs loses that pair. The order still contributes R100 to a report over all orders. Only a confirmed deletion of the **order** removes that sale. See [how grouped reports treat missing values](cache-and-groups.md#when-a-value-is-missing).

### Configure self-healing

No configuration is required. To customize when a repair may run, implement `IIndexRecoveryPolicy` in `InterfaceDB.Engine.Indexes`. Register your policy globally or for a specific repository. A keyed registration takes precedence.

```csharp
// ApplicationIndexPolicy implements IIndexRecoveryPolicy.
services.AddKeyedSingleton<IIndexRecoveryPolicy, ApplicationIndexPolicy>("orders");
```

`ShouldRecover(kind, attempt)` receives the operation and the attempt number, starting at one. It can decline recovery. It receives no record data and cannot override authorization, consistency checks or retry limits. For a directly configured TCP client or host, use the `IndexRecoveryPolicy` property on `TcpRepositoryOptions<TContract>` or `TcpSearchOptions` respectively. Client and host make their own decisions.

The `InterfaceDB.Indexes` meter reports `interfacedb.index.recovery.attempts` and `interfacedb.index.recovery.repairs` by `kind`. A single attempt can correct several local references. A successful remote rebuild counts once.

## Decide where the live index and restart copy belong

| Repository or host | Live index | Restart policy |
| --- | --- | --- |
| File or Memory | In-process memory | Rebuild from available records. A memory-only store needs its own source of records after restart. |
| Embedded SegmentCore or Atlas | In-process memory | Eligible stores default to a local catalog. Turn it off for memory-only indexing or set a background checkpoint interval. |
| TCP host with server search | Host memory, isolated by alias and authorized data partition | Memory only by default. Optionally save encrypted checkpoints to a dedicated SegmentCore store or an injected `ITcpSearchIndexStore`. |
| TCP client | Server search is preferred when supported. A client may opt into change-tracked searches. | The client setting is independent of host persistence. A phone does not need a local database to query the host. |

For embedded SegmentCore or Atlas, derive the new policy from the existing one. Pass it as `storagePolicy` when registering the provider. Choose one of these alternatives.

```csharp
var existing = configuration.StoragePolicy ?? StoragePolicy.Default;
var memoryOnly = existing with
{
    UsePersistentSearchIndexCatalog = false,
    SearchIndexWriteBehindInterval = null
};
var periodic = existing with
{
    UsePersistentSearchIndexCatalog = true,
    SearchIndexWriteBehindInterval = TimeSpan.FromSeconds(30)
};
```

The default embedded interval is null. Eligible stores checkpoint after a rebuild and on clean shutdown when dirty. Setting an interval coalesces changes in the background. The delay applies to the restart copy. The live index follows committed changes even with public notifications disabled. Dispose the owning provider asynchronously.

Unprotected embedded catalogs contain readable values. An eligible repository with an explicitly indexed encrypted field authenticates and encrypts the complete mixed catalog. Protected repositories without an eligible binding cannot persist a plaintext catalog. A TCP checkpoint uses its own encryption and must be bound to the correct dataset. Neither choice changes record durability, local-first or remote-first synchronization, or authorization. See [Save search indexes locally](local-search-indexes.md) for the complete host registration, encryption, dataset version and recovery rules.

## Put a selective filter on the TCP host

1. Declare the scalar properties and modes on the shared contract. Enable `WithServerSearch` for that alias on a host that can read the deployed serializer and types. A protected record view must also permit the property.
2. Leave `UseServerSearch` enabled on the client. Use `SearchFirstAsync` or `SearchManyAsync`. The client can send a bounded description of a supported filter. Arbitrary executable .NET code stays on the client.
3. Filter by indexed score inside the repository and check the unindexed note with `Where` on the response. A query with no safe server filter may need the complete authorized snapshot. Disable server search if filter values must stay on the client. Authorization errors never authorize a wider read.
4. Size host retention separately. `MaximumCachedPartitions` defaults to four per alias. Zero requests temporary indexes and requires `LocalIndex` to be unset. `MaximumRecords` and `MaximumBytes` bound a search dataset, with defaults of 10,000 and 64 MiB. They do not cap total process memory. Budget for concurrent users and index overhead.

A retained index contains searchable values and record keys. It never grants access or caches login tokens. Authorized users of the same stable partition may reuse that work. Different data partitions have distinct index state. For caller-dependent projections, keep temporary indexes. Opt into `ReuseStableProjectedIndexes` only for a supported plain record view when the approved indexed values are identical for every authorized reader of that partition, the decoder is deterministic and all changes reach the feed. The host still checks permissions and prepares the response for each caller.

See [server-side registration and fallback rules](tcp-repository.md#server-side-search), [projected index measurements](tcp-projected-index-reuse.md) and the [latest TCP comparison](tcp-comparison-20261224.md). Measure first use separately from repeated reads and restarts. [Checkpoint telemetry](telemetry.md#measuring-index-behavior) distinguishes a restored checkpoint from a rebuild.

### Follow one search from the host to the app

Assume `Score` has a range index, `Note` is readable and unindexed, and the host has enabled search. The application uses `players.QueryManyAsync(p => p.Score >= 50).Where(p => p.Note == "finalist").FirstOrDefaultAsync()`. Suppose the permitted records arrive in this order.

| Record | Score | Note | What happens |
| --- | ---: | --- | --- |
| A | 45 | finalist | The host excludes A by score. |
| B | 60 | reserve | B qualifies by score. The app rejects B when it checks the note. |
| C | 75 | finalist | C meets both conditions. The app returns C. |

The host receives the score condition. The app keeps `"finalist"` local. The stream can require several pages because the first candidate might fail the client check. If the requirement were a high score **or** a qualifying note, A would also qualify. Sending the score condition alone would miss A, so the client needs a wider set of authorized records. [See the TCP example](tcp-repository.md#server-side-search).

Three independent choices matter here.

- **Access** determines which records and fields can leave the host. Leaving an index off `Note` does not hide its value. Use a protected record view to restrict the fields a client can read.
- **Indexing** determines which conditions can narrow the set on the host. If most records exceed the score threshold, that index can still leave a large transfer. Measure the number of candidates and bytes, along with the number of results.
- **Reuse** determines how often the host needs to rebuild its search structures. It changes the cost of finding candidates. It does not change the filter or grant access. For cold builds of eligible plain records, `TcpSearchOptions.MaximumBuildConcurrency` defaults to one. The [host settings](tcp-repository.md#decoding-large-reads-on-the-client) explain when parallel decoding can help.

## Decide which cost to optimize

Start with a small set of indexes for frequent lookups. Each additional mode needs memory and more work on writes. Use the same data, permissions and serializer when you compare choices.

| What you observe | First check | A change to try |
| --- | --- | --- |
| A search by name scans | Inspect `ExplainSearch` and the requested comparison. A string's default modes cover equality and prefixes. | If these lookups are frequent, add the needed suffix or substring mode and keep the other modes in use. Preserve the comparison semantics. |
| A selective query repeats over TCP | Check whether the view varies by caller and whether the store supplies a complete change feed. | Retain eligible indexes in host memory. Keep caller-dependent projections temporary. |
| Only the first query after restart is slow | Measure store open, index recovery and the first complete result separately. | Compare a restart copy with a rebuild. Check memory, checkpoint size and shutdown time too. |
| An indexed query returns most records | Count candidates, payload bytes and final matches. | Add a selective condition if the question allows it. An index cannot remove the cost of returning all matching objects. |
| Writes consume more time after indexing | Check the properties that change frequently and which modes the application actually uses. | Remove one unused mode, recheck results against a scan and compare batch write time. |

In the [10,000-object TCP experiment](tcp-comparison-20261224.md#index-costs-at-first-use-and-after-restart), a SegmentCore host with MessagePack took **788 ms** from client start to the first complete result with a saved index, compared with **909 ms** when rebuilding. Host shutdown took **46 ms** and **5 ms**, respectively. These were single restart observations after a clean close. The later 951-row searches were about **5.6 ms** either way. A service that restarts frequently may benefit more from a checkpoint than one that runs for weeks.

### Where state lives

The built-in embedded providers register one `IIndexManager<TContract>` per database key and contract within a DI container. Creating another service scope can reuse that manager. Building a new root service provider creates a separate lifetime. Keep the root provider alive for the application and dispose it on shutdown.

- A **property index** points from searchable values to candidate record IDs. It is independent of the [object cache](storage-indexing-performance.md). Reusing the index still allows each caller to receive a separate committed copy.
- A **partition key index** helps the host enumerate keys in an already authorized scope. A tenant ID in a filter cannot grant access. See [data policies](data-access-policies.md).
- A **restart copy** holds derived index data. Write-behind controls when that copy is saved. The application's record commit and revision checks follow the storage policy even if the checkpoint is delayed.
- A **relationship** lets a query match keys in separate repositories. Each repository still owns its records, access checks and indexes. [Declare a relationship](relationships.md) if the question spans stores.

## Replace one part at a time with DI

For a replaceable nearest-neighbour algorithm or ordered cursor, see [query providers](query-providers.md). For [per-index pagination](pagination-strategies.md#match-index-capabilities-to-the-search), match the strategy to the input and choose the final page separately. Scalar factories can keep their existing interfaces. A separate capability can use the same database key.

To adjust how the planner estimates the overlap between two indexed filters, register [`IIndexStatistics`](query-planning.md#estimating-how-many-records-match-both-filters). Individual indexes keep their existing lookup counts.

The index has two independent in-memory responsibilities. An `IPropertyIndexFactory` creates the lookup structure for a scalar property. An `IIndexRepositoryFactory` creates a private repository of indexed rows keyed by physical ID. The default resident repository uses the memory storage primitives directly. Updating indexed values avoids serializing a second copy of every business object.

The following registration makes the defaults explicit for the `"People"` database. Replace either factory with your own implementation. Use this **instead of** the basic registration in Getting Started.

```csharp
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage.Memory;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

services.AddKeyedSingleton<IPropertyIndexFactory>("People", ManagedPropertyIndexFactory.Instance);
services.AddKeyedSingleton<IIndexRepositoryFactory>("People", ResidentStoreFactory.Instance);
services.AddRepository<IPerson>(new PersonOptions());
```

A database-specific registration takes precedence over the unkeyed service. Other databases keep their defaults. On a TCP host set `TcpSearchOptions.IndexFactory` and `IndexRepositoryFactory` for the alias. Client DI cannot change the host's algorithm. To change only where a TCP restart copy is kept, implement `ITcpSearchIndexStore` instead.

- Share stateless factories. Create a fresh, empty instance for each request, even when two databases use the same contract or row type. The index owner disposes those instances.
- Property lookups must preserve the comparison semantics. For `Search`, `SearchRange` and their estimates, `null` declines an operation. An empty result set asserts no candidates. `BorrowExact` follows a different contract. It must supply all exact matches or return `null` for no matches. Only use its borrowed set while holding the owner’s read lock. Never omit a possible match.
- The row repository uses ordinal physical keys and immutable replacements. Support concurrent readers and a single exclusive writer. Keep enumeration and copy order consistent until a mutation. Avoid callbacks, nested indexing or backing-store I/O inside this lock.
- Exercise the replacement against a scan with inserts, edits, deletes, repeated logical keys and restarts. Include each supported mode, empty results and independently authorized data partitions. Check the slowest broad reads as well as the fastest point lookup.

### Use the same interface in two databases

For example, a school can use `IPerson` for a current class and an independent practice dataset. Give the two registrations separate database keys. Both use the same attribute declarations. This example counts the property indexes created for `Practice`, leaving `Current` on its ordinary factory. The counter reports index creation, so it tells you which factory is active. It does not count searches.

The example uses two process-local memory stores so you can run it without creating files. Start with the `IPerson` and `Student` definitions in [Getting Started](getting-started.md). Use these registrations in a fresh container.

```csharp
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddSingleton<CountingIndexFactory>();
services.AddKeyedSingleton<IPropertyIndexFactory>("Practice",
    (sp, _) => sp.GetRequiredService<CountingIndexFactory>());
services.AddMemoryRepository<IPerson>("Current");
services.AddMemoryRepository<IPerson>("Practice");

await using var provider = services.BuildServiceProvider();
await using var scope = provider.CreateAsyncScope();
var current = scope.ServiceProvider.GetInterfaceDbRepository<IPerson>("Current");
var practice = scope.ServiceProvider.GetInterfaceDbRepository<IPerson>("Practice");
await current.InitializeAsync();
await practice.InitializeAsync();

await current.SaveAsync(new Student { Name = "Jane", Age = 22, Course = "Physics" });
var inPractice = await practice.SearchFirstAsync(p => p.Name == "Jane");
Console.WriteLine(inPractice is null); // True

var counter = provider.GetRequiredService<CountingIndexFactory>();
Console.WriteLine(counter.Created > 0); // True

public sealed class CountingIndexFactory(IPropertyIndexFactory inner) : IPropertyIndexFactory
{
    private int _created;
    public int Created => Volatile.Read(ref _created);

    public IPropertyIndex Create(Type valueType, IndexFeatures features)
    {
        var index = inner.Create(valueType, features);
        Interlocked.Increment(ref _created);
        return index;
    }
}
```

The repository registrations supply the unkeyed default through DI as `inner`. Application code resolves the repository by key. Only the diagnostic code reads the counter. Each call returns a fresh index. The diagnostic counter is shared by the factory for that registration. Creating the keyed repository can create its indexes before the first search. To specialize one algorithm, handle the supported type and features in `Create` and delegate the rest to `inner`. To keep the algorithm and replace only resident row storage, use a keyed `IIndexRepositoryFactory` instead.

For repeated range conditions, an index returned by your factory can implement `IPropertyIndexRangeOrder`. Its `RangeComparer` must compare the **normalized** values in exactly the order used by `SearchRange`. This lets the [planner](query-planning.md) collapse redundant bounds before estimating matches. Return `null` for an index with no range support. If your range ordering is private, omit this optional interface. InterfaceDB will continue to ask your provider for bounded estimates on that property.

Database keys select registrations. Apply the normal [access policy](data-access-policies.md) for users and tenants. For disk-backed registrations give independent databases distinct storage roots too.
