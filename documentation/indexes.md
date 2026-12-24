# Choosing and configuring indexes

An index helps InterfaceDB find candidate record IDs before it loads complete objects. Start with the properties that appear in frequent, selective searches. Keep the database as the source of truth. An index can be rebuilt from its records.

For a first setup, add `[SearchIndex]` to the contract, call `SearchManyAsync` and check the plan. File, Memory, SegmentCore and Atlas support the same declarations. For TCP, also enable search on the host alias. You can change the lookup algorithm, the in-memory repository or the restart policy separately.

## Pick the right lookup

| What the caller knows | Where to start |
| --- | --- |
| The physical ID of one record on a TCP repository | `ITcpRecordReader<TContract>.GetByRecordIdAsync`. The host still checks access. |
| A business key created by the configured `FileNameFactory` | `QueryFirstByStorageKeyAsync` or `QueryManyByStorageKeyAsync`. A logical key can name several records. |
| Values such as a name, a price or a date | `SearchFirstAsync` or `SearchManyAsync` with an expression and property indexes. |
| A relationship between two local repositories | A [relationship](relationships.md) declared by attribute or DI. Each store keeps its own indexes and revisions. |
| An arbitrary .NET predicate, including a custom method | `QueryManyAsync` scans. With `SearchManyAsync` the planner can sometimes narrow a search first using a separate indexed condition. |

## Choose modes per property

This is the contract from [Getting Started](getting-started.md). The same repository can hold students, employees and senior citizens. They share the contract indexes.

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

| Mode | Example filter | When to pay for it |
| --- | --- | --- |
| `Exact` | `p.Role == "Student"` | Equality, especially when few records match. The managed provider maps values to their record IDs. |
| `Range` | `p.Age >= 18 && p.Age < 25` | Ordered bounds. The planner can combine lower and upper bounds on one property. |
| `Prefix` | `p.Name.StartsWith("Ja", StringComparison.Ordinal)` | Leading text. The managed provider uses a RadixForge prefix index. |
| `Suffix` | `p.Name.EndsWith("ne", StringComparison.Ordinal)` | Trailing text, such as a file extension. A second radix index uses the reverse direction. |
| `Contains` | `p.Name.Contains("an", StringComparison.Ordinal)` | Frequent substring searches. Add `Contains` to `Name` above to index these. Budget for additional text fragments and rechecking candidates. |

A plain `[SearchIndex]` selects defaults by type. An explicit combination **replaces** those defaults. For example, `[SearchIndex(SearchIndexMode.Suffix)]` alone loses the dedicated prefix and exact paths. Use `|` to keep the modes you need. `All` requests every applicable mode and can add substantial memory and update cost.

| Value type, including nullable variants | Default modes |
| --- | --- |
| `string` | Exact and prefix |
| `bool`, enum, `Guid` | Exact |
| Integer and floating-point numbers, `decimal`, `char`, `DateTime`, `DateTimeOffset`, `TimeSpan` | Exact and range |

- An ordinary property has no search index until selected. Put `[SearchIndex]` on the whole interface or class to include eligible members with their type defaults. Override individual members with explicit modes or exclude them with `[NotSearchIndexed]`. Prefer a small explicit set for write-heavy stores.
- For local searches, explicitly mark a complex parent member to discover its eligible scalar children. Collections are not flattened. Use direct, readable contract properties for portable TCP filters. Put a concrete-only index on the implementation when searching that implementation locally.
- `[EncryptedStorageField]` members are skipped by type-wide discovery. Explicitly indexing one fails configuration. A `[StorageAccessClaim]` criterion requires a string and includes an exact index. It cannot be excluded or field-encrypted. [Access policy](data-access-policies.md) still determines which records a caller may see.
- Preserve the intended text semantics. Use ordinal comparisons for ordinal data. One-argument `StartsWith` and `EndsWith` are culture-sensitive. Switching them to ordinal can change the answer. The planner can scan or recheck values to preserve the requested comparison.

## Check what a search can do

With the initialized `people` repository and DI provider from Getting Started, use the database's `EnvelopeDICacheKey` to select the local index manager.

```csharp
using Idb.Libraries.Abstractions.Services.Indexes;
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

A search for `Age >= 18 && IsEligible(person)` may use age to narrow candidates before the original predicate runs. For `Age >= 18 || IsEligible(person)`, using age alone would lose younger eligible people. Each branch needs a safe candidate source or a wider scan is necessary. Broad ranges can also be cheaper to scan. [Query planning](query-planning.md) explains estimates, residual predicates and fallbacks.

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

An embedded catalog contains readable values. Protected stores that prohibit plaintext catalogs stay memory-only. A TCP checkpoint uses its own encryption and must be bound to the correct dataset. Neither choice changes record durability, local-first or remote-first synchronization, or authorization. See [Save search indexes locally](local-search-indexes.md) for the complete host registration, encryption, dataset version and recovery rules.

## Put a selective filter on the TCP host

1. Declare the scalar properties and modes on the shared contract. Enable `WithServerSearch` for that alias on a host that can read the deployed serializer and types. A protected record view must also permit the property.
2. Leave `UseServerSearch` enabled on the client. Use `SearchFirstAsync` or `SearchManyAsync`. The client can send a bounded description of a supported filter. Arbitrary executable .NET code stays on the client.
3. For an indexed score and an unindexed note joined by `&&`, the server can select by score and the client checks the full predicate on authorized results. A query with no safe server filter may need the complete authorized snapshot. Disable server search if filter values must stay on the client. Authorization errors never authorize a wider read.
4. Size host retention separately. `MaximumCachedPartitions` defaults to four per alias. Zero requests temporary indexes. `MaximumRecords` and `MaximumBytes` bound a search dataset, with defaults of 10,000 and 64 MiB. They do not cap total process memory. Budget for concurrent users and index overhead.

A retained index contains searchable values and record keys. It never grants access or caches login tokens. Authorized users of the same stable partition may reuse that work. Different data partitions have distinct index state. For caller-dependent projections, keep temporary indexes. Opt into `ReuseStableProjectedIndexes` only when the approved indexed values are identical for every authorized reader of that partition, the decoder is deterministic and all changes reach the feed. The host still checks permissions and prepares the response for each caller.

See [server-side registration and fallback rules](tcp-repository.md#server-side-search), [projected index measurements](tcp-projected-index-reuse.md) and the [latest TCP comparison](tcp-comparison-20261224.md). Measure first use separately from repeated reads and restarts. [Checkpoint telemetry](telemetry.md#measuring-index-behavior) distinguishes a restored checkpoint from a rebuild.

## Replace one part at a time with DI

The index has two independent in-memory responsibilities. An `IPropertyIndexFactory` creates the lookup structure for a scalar property. An `IIndexRepositoryFactory` creates a private repository of indexed rows keyed by physical ID. The default resident repository uses the memory storage primitives directly. Updating indexed values avoids serializing a second copy of every business object.

The following registration makes the defaults explicit for the `"People"` database. Replace either factory with your own implementation. Use this **instead of** the basic registration in Getting Started.

```csharp
using Idb.Core.Abstractions.Indexes;
using Idb.Core.Indexes;
using Idb.Storage.Abstractions.Memory;
using Idb.Storage.Memory;
using Idb.Libraries.Implementation.Extensions;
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
