<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Search Index Strategies

InterfaceDB keeps in-memory secondary indexes per eligible property. Indexes
produce physical envelope keys; the repository materializes those envelopes and
evaluates the complete compiled predicate before returning a result. Candidate
indexes therefore improve retrieval without weakening query correctness.

## Who owns a result collection?

An index search returns a collection the caller owns. Return it directly when the next step needs the same contents, ordering, equality rules and lifetime. A query may intersect or union its own candidate set in place. A borrowed exact posting stays inside its owner's read lock. Changing it would change the index for every reader.

When the caller needs a different shape, fill the final destination during traversal where possible. For example, a prepared text search uses its estimate to size one ordinal set, and RadixForge visits the matches directly. A combined page can share the same read-only list with its only branch when their ordering and membership agree. Different visibility, order, projection or lifetime can require a separate result.

For `K` matches, creating an intermediate list and copying its references into a set adds an `O(K)` pass and `O(K)` temporary storage. Removing the list saves that work. Returning all `K` matches still takes at least `O(K)` time. Handing off an existing collection reference costs `O(1)`.

## Exact Equality

`==` uses dictionary-to-key-set semantics. This remains the fastest and
simplest property equality path; RadixForge is not used as a dictionary
replacement. Equality on the repository's logical storage identity remains the
envelope catalog's responsibility.

## Ordinal Prefixes And Suffixes

`string.StartsWith(prefix, StringComparison.Ordinal)` uses
`RadixIndex<string, string>` with `RadixKeyCodecs.Utf16Ordinal` in direct
mutation mode. Prefix estimates use `CountByPrefix`, and retrieval visits the
matching subtree into a pre-sized ordinal key set.

`string.EndsWith(suffix, StringComparison.Ordinal)` uses a second radix index
with a reverse UTF-16 codec. Reversing both stored and query code units turns an
ordinal suffix relationship into a prefix lookup without allocating reversed
strings.

The one-argument `StartsWith` and `EndsWith` overloads use the current culture.
For an isolated-read provider, a single such predicate on a directly declared
contract property with a nonempty string literal can scan the original values
held by the search index. The property must have the corresponding prefix or
suffix mode. `ExplainSearch` describes this linear scan. Only candidates are
loaded and the predicate is evaluated again, including on null candidates.
This preserves culture and null semantics and can reduce payload reads.

With 16,384 to 131,072 indexed records inclusive and enough read concurrency,
this scan copies references to the indexed entries under a read lock. It then
releases the lock and evaluates slices using the caller's current culture.
The scan uses at most eight workers, bounded by processor count and configured
read concurrency. The temporary snapshot holds up to 2 MiB of references on
a 64-bit runtime for each concurrent scan. Workers merge candidates in the
original order. Low-memory profiles, a single reader and sizes outside the
window keep the sequential scan.

An ordinal radix lookup remains preferable where ordinal comparison is intended.
Other culture-aware overloads, ignore-case overloads and ineligible expressions
retain the normal scan when there is no other usable access path.

## Literal Ordinal Contains

A property configured with `SearchIndexMode.Contains` owns a RadixForge
`AdaptiveGramIndex<string>`. It maps n-gram postings to physical keys, intersects
selective postings, and verifies the actual substring to eliminate gram false
positives. Both of these shapes are indexable:

```csharp
item => item.Name.Contains("ann")
item => item.Name.Contains("ann", StringComparison.Ordinal)
```

The one-argument `Contains` overload is ordinal in .NET. Ignore-case and
culture-aware overloads are not indexable by this structure.

`!item.Name.Contains(term)` does not create a second physical index. A negative
predicate is normally broad, so it remains a residual filter behind another
positive index path. If it is the only condition, InterfaceDB scans rather than
allocating the complement of a potentially small posting set.

Contains is explicit rather than part of the string default because posting
lists consume additional memory and add write work.

## Ordered Ranges

`>`, `>=`, `<`, and `<=` use a typed adaptive range manager. Two compatible
bounds on the same property, such as `Age >= 18 && Age < 65`, become one bounded
index query.

The mutable strategy is selected by distinct-value cardinality:

| Distinct values | Strategy |
|---:|---|
| 0–1,024 | `SortedList<TValue, HashSet<string>>` with binary bounds |
| 1,025–4,095 | Keep the current strategy as a hysteresis band |
| 4,096+ | RadixForge direct mode when an order-preserving codec exists |

When a radix-backed index falls to 1,024 distinct values, it migrates back to
sorted buckets at that mutation boundary. The thresholds select a structure;
they do not limit how many values or records can be stored.

InterfaceDB uses RadixForge codecs for strings and fixed-width integers.
Internal order-preserving codecs cover `float`, `double`, `decimal`, `DateTime`,
`DateTimeOffset`, and `TimeSpan`. Unsupported explicit range types stay on the
correct sorted-bucket path.

The table uses `d` distinct values, `r` matching buckets, `m` records sharing
one value and `k` returned physical keys. The sorted estimate sums the
smaller side of the range and uses the total when taking the complement.

| Strategy | Estimate | Materialize | Distinct-key mutation |
|---|---|---|---|
| Sorted buckets | `O(log d + min(r, d - r))` | `O(log d + r + k)` | `O(d)` insertion/removal |
| Fixed-width radix | bounded key-depth navigation | navigation + `O(k)` | bounded key depth plus up to `O(m)` to maintain an ordered terminal on removal |

No index can avoid `O(k)` when it must materialize `k` keys. The gain is avoiding
an `O(d)` scan of every distinct value before output begins.

## Planner Strategy

The planner obtains cardinality estimates from the current index data. For an
`AND`, it starts with the lowest-cost path and considers additional
intersections. An intersection is accepted only when the estimated reduction
exceeds its key-set cost. The [load weights](query-planning.md#cache-aware-costing)
are highest for `MetadataOnly`. Isolated `StrongObject` reads and `WeakObject`
reads share the next weight. A shared strong cache has the lowest weight.

Compatible range comparisons are consolidated before costing. Unsupported or
negative terms remain residual filters if another positive path safely bounds
the query. An `OR` unions branch candidates only when every branch is plannable;
one unbounded branch forces a full scan so no valid result is omitted.

The final compiled expression validates all candidates. Call
`IIndexManager<TContract>.ExplainSearch` to inspect the selected plan without
executing the query. See [Query Planning](query-planning.md).

## Encrypted Members

Type-wide indexing skips encrypted properties. An explicit index also requires `AllowSearchIndex = true` on the field's encryption attribute. Review `IDB008` and [the memory and persistence trade-offs](storage-text-search.md#search-protected-fields-deliberately). An unprotected catalog cannot store protected values.

## Registering a different strategy

Select modes on the contract first. To change a lookup algorithm, supply `IPropertyIndexFactory`. To change the resident rows, supply `IIndexRepositoryFactory`. Each registration can have its own pair. The [keyed registration example](indexes.md#replace-one-part-at-a-time-with-di) uses the defaults explicitly. TCP hosts select factories independently for each alias. [Index persistence](local-search-indexes.md) is a separate option.

## Attribute Defaults

`[SearchIndex]` defaults are:

- `string`: exact + ordinal prefix;
- `bool`, enums, and `Guid`: exact;
- other supported comparable scalar values: exact + range.

Use an explicit mode combination for suffix or contains workloads:

```csharp
[SearchIndex(
    SearchIndexMode.Exact
    | SearchIndexMode.Prefix
    | SearchIndexMode.Suffix
    | SearchIndexMode.Contains)]
string Email { get; set; }
```

`[NotSearchIndexed]` excludes a member inherited from a type-level declaration.

## Measured Direction

The 100,000-item .NET 10 ShortRun showed adaptive-gram contains at 44.36
microseconds versus 3,173.83 microseconds for a full ordinal scan, about 71.5
times faster for the rare-term workload. It also showed why intersection must
be conditional: always intersecting a broad conjunction took 5,480.59
microseconds, while the best single index plus residual filtering took 2,426.34
microseconds. In that earlier measurement the strong-cache planner used a
load weight of 2 and chose the latter shape at 2,503.28 microseconds. See the
[full object comparison](indexed-reads-20261212.md) for isolated cache reads.

These are isolated in-memory index benchmarks. File-backed materialization can
make reducing candidates far more valuable, which the cache-aware cost model is
designed to represent.

## Word and vector searches

Use `SearchIndexMode.FullText` for normalized word postings or `SearchIndexMode.Vector` with a registered embedding provider for exact nearest-neighbour selection. Both can share a property with scalar modes. See [typed search and grouping](storage-text-search.md). Fuzzy search, culture-aware scalar indexes and built-in combined relevance algorithms remain separate work.
