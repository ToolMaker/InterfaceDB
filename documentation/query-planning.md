<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Query Planning

In the current source build, [filter validation](indexed-filters.md) checks all referenced row members before planning. Both `Query*` and `Search*` require declared indexes. An expression can still contain an operator that the index cannot satisfy directly.

InterfaceDB's expression search path separates candidate retrieval from final
predicate validation. The planner chooses indexes that can safely narrow the
physical envelope keys; the repository then loads those candidates and applies
the original expression.

## Query Vocabulary

- A **predicate** is a condition from the LINQ expression.
- An **access path** is one exact, range, prefix, suffix, or contains index lookup.
- A **residual predicate** is evaluated after candidate retrieval.
- A **plan** is a full scan, index scan, intersection, or union.
- **Cardinality** is the estimated number of candidate physical keys.
- **Cost** is a relative score combining key-set work and expected object loads.

## Declaring Indexes

```csharp
[StorageScope(VersionTag = "1.0.0")]
public interface IPerson : IStoredContract<IPerson>
{
    [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.Range)]
    int Age { get; set; }

    [SearchIndex(SearchIndexMode.Exact)]
    string Role { get; set; }

    [SearchIndex(
        SearchIndexMode.Prefix
        | SearchIndexMode.Suffix
        | SearchIndexMode.Contains)]
    string Name { get; set; }
}
```

`SearchIndexMode.All` covers the applicable **scalar** modes. Suffix and contains add resident data. [Full-text and vector search](storage-text-search.md) each require their own explicit flag. For a worked comparison with the same field, [run the catalogue](guide/source-catalogue.md).

## Supported Expression Shapes

```csharp
person => person.Role == "Student"
person => person.Age >= 18 && person.Age < 65
person => person.Name.StartsWith("Ann", StringComparison.Ordinal)
person => person.Name.EndsWith("son", StringComparison.Ordinal)
person => person.Name.Contains("ann")
person => person.Name.Contains("ann", StringComparison.Ordinal)
```

One-argument `Contains` is ordinal and indexable. One-argument `StartsWith` and
`EndsWith` preserve the current culture. When the [indexed text scan](search-index-strategies.md#ordinal-prefixes-and-suffixes)
applies, the planner filters stored index values before loading matching records.
It still examines every indexed value. Other culture-aware and ignore-case
overloads use the normal scan.

## Planning An AND

[Field permissions](query-access.md) apply to every referenced field before the engine consults estimates. The repository rejects a denied predicate as a whole. This includes properties used only by a residual expression.

For `A && B && C`, the planner follows these steps.

1. Flattens the conjunction and groups range comparisons by property path within that branch.
2. Combines repeated limits where the provider supplies an ordering, then asks for current estimates on the remaining candidate paths.
3. Starts with the fewest estimated candidates, using cost to break ties.
4. Estimates the candidate reduction from each remaining path.
5. Adds an intersection only when its projected saving exceeds the set-operation cost.
6. Applies unsupported and negative conditions as residual predicates.
7. Validates every candidate with the complete compiled expression.

This is more robust than always picking indexes in declaration order or always
intersecting them. The smallest set is generally the best starting point, but a
second broad set can cost more to build than the object loads it avoids.

For example, `Age >= 18 && Age > 21 && Age <= 65 && Age < 65` needs one index interval, `21 < Age < 65`. On each execution the built-in index uses its own ordering to pick the highest lower bound and lowest upper bound. Strict comparisons win ties. Repeated lower or upper limits also collapse to one condition. Contradictory limits return no matches. Different properties and separate OR branches keep their own bounds. A limit that cannot be normalized remains subject to ordinary planning and the final predicate check.

For `T` terms this grouping pass uses expected `O(T)` time and space with bounded path lengths and constant-time comparisons. This describes grouping alone. Sorting `A` candidate paths still costs `O(A log A)`, and index lookup, reading matches and verifying predicates add separate work. A [custom provider](indexes.md#replace-one-part-at-a-time-with-di) can opt into the same ordering optimization. For an opaque ordering, the planner still compares estimates for each supported lower and upper pair on that property. With `L` lower and `U` upper limits, this can require `L × U` estimates.

The built-in exact and range providers can reuse the posting list or interval prepared for this read. The planner keeps these references within the read lock. Cached plans never hold mutable buckets or estimates from another read. For `D` distinct sorted values and `B` matching buckets, the sorted index locates boundaries and counts the smaller side in `O(log D + min(B, D − B))`. It maintains a total across all postings so it can subtract excluded counts. Returning `K` individual keys still takes at least `O(K)` work. Providers without this capability continue through their usual estimation and lookup methods.

When an intersection is worthwhile, an exact or sorted range index can filter
the current candidate set in place. Only the query owns that set. Index buckets
stay read-only. For a range matching more than half of the records, removing
keys outside the range can be cheaper. This requires a value for every record.
If any value is absent, including a missing nested property, the planner uses
the matching buckets directly. The smaller candidate set still determines
the iteration order for an intersection. Use an explicit sort when an
application needs stable ordering across different plans.

## Estimating how many records match both filters

Suppose 512 orders match a city and 1,024 match a country in a store of 4,096 orders. If the two facts were independent, the expected overlap would be `512 × 1,024 / 4,096 = 128`. If every order from that city is already in the selected country, the true overlap is 512. Looking up the country as well would remove no candidates. The repository still checks the country before returning any order.

Each index supplies its own lookup count or estimate. The default planner uses the independence calculation for overlap, with a minimum estimate of one for nonempty inputs. It can ask an optional [`IIndexStatistics` provider](../src/InterfaceDB.Core.Abstractions/Indexes/IIndexStatistics.cs) for a better estimate when considering two individual index paths. It skips this call for a small first set, a second path covering the whole store, protected fields and combinations that already represent a union or intersection. Further decisions about a combined set use the standard calculation. Full-text scoring, vector ranking and store counts are independent of these estimates.

### Supply a custom estimate

Implement `IIndexStatistics.EstimateIntersection(in IndexIntersection pair)` from `InterfaceDB.Engine.Indexes`. It receives the contract type, the two field names, kinds of comparisons, input sizes and population size. There are no filter values, user credentials or record keys in the request. See [using measured overlap from analytics](analytics.md#use-report-counts-for-index-planning) for a working provider.

- Return `null` when the provider has no applicable estimate. The planner ignores values outside the possible range from `max(0, left + right − total)` through `min(left, right)`. A zero estimate never proves that the result is empty.
- Register the provider with `AddKeyedSingleton<IIndexStatistics>("orders", provider)` for one database or `AddSingleton<IIndexStatistics>(provider)` for a stateless global default. A keyed provider takes precedence. Resolve dependencies at registration. Keep data from different stores and authorization scopes separate.
- A TCP host chooses its own `TcpSearchOptions.IndexStatistics` per alias. A client can set `TcpRepositoryOptions<T>.IndexStatistics` for client-side planning. The two sides do not exchange statistics. Use a stateless provider on aliases shared by multiple security scopes.
- The callback runs under an index read lock and can be called concurrently. Keep it fast and in memory. Never call a repository, run a report, perform network I/O or wait for updates in the callback. Provider exceptions propagate. Use `null` for unavailable advice.

For `A` candidate paths the planner considers at most `A − 1` additional paths. With constant-time advice this adds at most linear work after the `O(A log A)` sort. The planner reuses its sorted list and needs constant extra space for each decision. Planning still uses `O(A)` space for the candidate plans. Reading, checking and returning the actual matches have their own costs.

## Cache-Aware Costing

The same index cardinalities can justify different plans depending on object
materialization cost:

| Object cache mode | Relative avoided-load value | Expected tendency |
|---|---:|---|
| `MetadataOnly` | 64 | More willing to intersect to avoid file reads/deserialization |
| `WeakObject` | 12 | Balanced |
| `StrongObject` with isolated reads | 12 | Account for making a private copy on every cache hit |
| `StrongObject` with shared reads | 2 | Prefer one selective path unless intersection saves substantially |

The weights express relative cost. The built-in File, SegmentCore and Atlas
repositories return isolated copies. A second index can save considerable
work by reducing the number of objects copied even when every record is in
memory. A repository that exposes mutable cached instances keeps its existing
live-object checks. `ExplainSearch` uses the same weights as execution.

## OR And Negative Predicates

An `OR` plan unions candidates only if every branch can produce a safe candidate
set. If one branch uses an unsupported operator on an indexed property, the planner
can scan to avoid dropping valid rows. A branch reading an unindexed property
fails validation even when another branch has a selective index.

A negative predicate such as `!person.Name.Contains("test")` is normally too
broad to materialize as an index complement. Behind a positive condition, it is
a residual filter:

```csharp
person => person.Role == "Student" && !person.Name.Contains("test")
```

Without a positive anchor, it scans.

## Inspecting A Plan

After repository initialization use the same DI key as the repository. Here the key is `"People"` from [Getting Started](getting-started.md). `ExplainSearch` inspects the local plan without loading results. Use host-side measurements for a TCP search.

```csharp
using InterfaceDB.Engine.Indexes;
using Microsoft.Extensions.DependencyInjection;

var indexManager = provider.GetRequiredKeyedService<IIndexManager<IPerson>>("People");
var plan = indexManager.ExplainSearch(
    person => person.Role == "Student" && person.Age >= 18);

Console.WriteLine(plan.PlanText);
Console.WriteLine(plan.UsesIndexes);
Console.WriteLine(plan.EstimatedCandidateCount);
Console.WriteLine(plan.EstimatedCost);
Console.WriteLine(plan.ResidualPredicateCount);
```

To check range grouping, try `person => person.Age >= 18 && person.Age > 21 && person.Age <= 65` on an indexed `Age`. With the built-in range provider, look for one bounded interval in `PlanText`. The interval excludes 21 and includes 65. If you capture a limit in a variable, changing it before the next call changes the interval. Estimates can also change when records are inserted, updated, removed or rebuilt.

See the [paired planner measurements](performance-results.md#planner-journal-and-tcp-search) for fresh and reused expressions. The measurements separate planning time from the cost of retrieving and verifying matches.

## Correctness And Lifecycle

Exact, range, prefix, suffix, and contains indexes are updated on insert,
replacement, and removal. Index access is synchronized for concurrent readers
and writers. Candidate validation remains the final authority, so an index is a
retrieval optimization rather than a replacement for expression semantics.

## Benchmarking

```powershell
dotnet run -c Release --project .\StorageBenchmarks.Transactions -- --planner-validate
dotnet run -c Release --project .\StorageBenchmarks.Transactions -- --planner-quick
dotnet run -c Release --project .\StorageBenchmarks.Transactions -- --planner-benchmark --filter "*" --job short
```

The [December indexed-read comparison](indexed-reads-20261212.md) covers the
current planner with full object reads and both serializers. The earlier
.NET 10 ShortRun below measured the in-memory planner at 100,000 records
before the isolated-read adjustment.

| Operation | Mean | Allocated |
|---|---:|---:|
| Full contiguous scan, broad conjunction | 302.72 us | 0 B |
| Previous smallest-single-index plan | 2,426.34 us | 1,509,285 B |
| Always intersect all usable indexes | 5,480.59 us | 2,557,760 B |
| Cost-aware plan in strong-cache mode | 2,503.28 us | 1,510,442 B |
| Full ordinal scan, rare contains | 3,173.83 us | 0 B |
| Adaptive gram contains path | 44.36 us | 4,897 B |

The contiguous scan result is intentionally included: on already-resident
objects and broad results, a linear array walk can beat hash-set materialization.
It does not represent metadata-only file-backed retrieval. The useful planner
finding is that unconditional intersection was about 2.26 times slower than the
single path, while the cost-aware strong-cache plan rejected it. The contains
index was about 71.5 times faster than the full ordinal scan for its workload.

BenchmarkDotNet writes the complete local report under
`BenchmarkDotNet.Artifacts/results/QueryPlannerBenchmarks-report-github.md`.

## Reusing Query Work

### Ordinary predicates

The compiled predicate cache can reuse supported expression shapes. The planner also weakly caches flattened AND/OR terms, member paths and range groups for a repeated expression instance. Expressions and closures can still be collected.

Captured bounds, string-comparison modes, index counts and access-path selection remain live on every execution. A fresh expression rebuilds its syntax groups. The historical benchmark table above predates these changes. For another end-to-end workload see [TCP search and edit costs](tcp-comparison-20261224.md).

### Continuation queries

[Typed pages](query-pages.md) add a bounded structural plan cache. A plan can reuse projected index requirements, a Boolean merge program and sort fields across compatible expression trees. Each call still binds its own captured values and authorizes the current view. Automatic strategy selection runs again for a fresh request. A continuation must use its original strategy and query binding.

[Pagination policies](pagination-strategies.md) resolve independently for each active input and for the final ordered result. Direct rank is valid only when the requested interval contains every qualifying row in order. Intersections, visibility masks and ranking can invalidate that assumption. A sparse checkpoint counts qualifying records. A retained result stores the bounded selection and evidence. [Measured costs](pagination-measurements.md) compare these choices.

Inspect `page.Diagnostics` to tell a plan cache hit from a resumed ranking. A warm plan can run a new nearest search. A resumed retained result reads the selected revisions without calling the ranker again. See [execution costs and counters](query-providers.md#read-the-diagnostics).

## Replacing an index

Use [separate factories](indexes.md#replace-one-part-at-a-time-with-di) for the lookup algorithm and the resident row repository. Both must preserve safe candidate selection. [Checkpoints](local-search-indexes.md) can shorten restarts without changing a predicate.

## Next Improvements

- Add richer distribution/correlation statistics beyond cardinality estimates.
- Measure catalog recovery and rebuild costs on very large datasets.
- Evaluate explicitly defined ignore-case and fuzzy indexes. Existing word matching uses normalized terms and existing vector matching uses an application-supplied model.

## Correctness safeguards

See [storage correctness fixes](storage-correctness-upgrade.md) for numeric-conversion fallback, index-failure recovery, and cache-aware indexed searches, live-cache checking costs, and effective fallback explanations.
