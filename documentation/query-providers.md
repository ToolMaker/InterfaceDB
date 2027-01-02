<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Query providers, budgets and diagnostics

[Page a query](query-pages.md) · [Index declarations](indexes.md) · [Query planning](query-planning.md) · [Configure pagination](pagination-strategies.md) · [Control query access](query-access.md)

This reference covers the current source build. The repository owns filtering, authorization, the result type, page boundaries and bookmark checks. Applications can replace the lookup algorithm, embedding provider, ranker and navigation policy separately.

## Choose an extension point

| To change | Register | Lifetime and ownership |
| --- | --- | --- |
| Scalar lookup, prefix or range algorithms | `IPropertyIndexFactory` | A factory creates the index for a property. [Scalar registration](indexes.md#replace-one-part-at-a-time-with-di) |
| Combining repeated scalar bounds | `IPropertyIndexRangeOrder` | Optional on the property index returned by the factory. The comparer orders normalized values for one property. [Range grouping](query-planning.md#planning-an-and) |
| Storage of indexed values | `IIndexRepositoryFactory` | Each owner receives a private, initially empty row repository. |
| Text to coordinates | `ITextEmbeddingProvider` or `ITextEmbeddingResolver` | A resolver selects the provider for each contract and property. Returning null disables that branch. |
| Nearest-neighbour retrieval | `IVectorIndexFactory` | Creates an `IVectorIndex` per indexed property and view. The owning store disposes it. |
| Ordered traversal | `IOrderedPageIndexFactory` | Creates a private `IOrderedPageIndex` for a complete sort layout. |
| Aggregate score | `IMultiIndexRanker` | Opt-in for search clauses. None is installed by default. |
| Reusable planning policy | `IQueryPlanner`, `IQueryPlanCache` | Share only structural information. Bound the cache and coordinate concurrent callers. |
| Per-index retrieval | `IIndexPageStrategy` | Select a supported physical path and optional batch size for a property and mode. |
| Final traversal and response size | `IPageStrategy`, `IPaginationStrategyResolver` | Choose a compatible strategy for the complete result. |
| Custom final page lengths | `ICombinedPagePartitioner` | Supply a partitioner through a retained `PageDelivery`. It acts on ordered match evidence once. |
| Application scope and retention | `IQueryAccessScope`, `IPageWindowStore` | Read the current scope per request. Keep the window service alive across requests. |

The registration key must match the repository's DI key. Use the alias as that key if you manage separate TCP hosts by alias. A keyed registration takes priority over a global registration. A property factory may also implement the optional vector or order interface. For those capabilities a separate keyed factory wins, followed by the keyed property factory, the global capability, the global property factory and the built-in default. Existing scalar providers have no new mandatory members.

## Replace nearest-neighbour selection

This example uses the built-in exact index explicitly. In the [source catalogue](examples/SourceCatalogue/Program.cs), replace the registration block with the following code. Substitute your `IVectorIndexFactory` implementation on the second line to change the algorithm.

```csharp
var services = new ServiceCollection();
services.AddKeyedSingleton<IVectorIndexFactory, ExactVectorIndexFactory>("catalogue");
services.AddKeyedSingleton<ITextEmbeddingProvider>("catalogue", new DemoModel());
services.AddKeyedSingleton<IQueryPlanCache>("catalogue", new QueryPlanCache(128));
services.AddKeyedSingleton<IPageWindowStore>("catalogue", (_, _) =>
    new MemoryPageWindowStore(new PageWindowLimits { Lifetime = TimeSpan.FromMinutes(1) }));
services.ConfigurePagination<IProduct>("catalogue", p =>
    p.Index(x => x.Description, SearchIndexMode.Vector).Prefer<NativeIndexStrategy>());
services.AddMemoryRepository<IProduct>("catalogue");
```

See the [vector contract](../Idb.Libraries/Abstraction/Services/Indexes/VectorIndexes.cs), the [reference algorithm](../Idb.Libraries/Implementation/Indexes/ExactVectorIndexFactory.cs) and a [working alternative provider with keyed registrations](../InterfaceDb.Tests/QueryPageTests.Providers.cs). The reference implementation scans eligible coordinates and keeps a bounded heap of the best `k`. A smaller page size does not reduce the initial distance work.

1. `Create` receives the contract, property, model and protection flag. Allocate isolated state. The model identifies its name, version, dimensions and metric. Change its version when the meaning of its coordinates changes. Rebuild incompatible indexes.
2. `Upsert` publishes an insertion or replacement. `Remove` handles deletion or loss of a vector. Support `Clear`, repopulation and `Dispose`. A rejected write cannot publish a new neighbour. The built-in provider borrows indexed vectors at selection time and needs no second table.
3. `Select` receives the **eligible** view for this request. Apply that constraint before choosing the best `k`. A global top ten followed by a tenant check can miss all ten valid neighbours. A stateful index must handle overlapping committed updates and use the supplied version of each eligible candidate. Never retain the request view or write through borrowed memory.
4. Return unique eligible keys and finite native scores in best-first order. Break ties by ordinal key. Report the distance evaluations actually made. Supply up to `k` results, filling the request when enough eligible vectors exist. Respond to cancellation. Keys and coordinates are private.
5. Set `Precision` to `Exact` or `Approximate`. The default request requires exact search. To permit approximation, pass `allowApproximate: true` on every page and inspect `Diagnostics.Precision`. This permits a registered approximate algorithm. It does not install one. Validate any new provider against the exact reference for your datasets.

`IDirectVectorSelection` is optional. Implement `SelectDirect` only when a non-paged request benefits from a distinct path. Otherwise the same `Select` handles both cases. On a single unranked branch the engine skips the union. It can request a shorter nearest prefix for `First`, `Single` or an offset slice. A continuation query keeps the original nearest limit. The engine still checks membership, ordering, score bounds and completeness. The provider is responsible for the quality and truth of its reported scores and precision.

Model calls must be thread-safe. The engine validates dimensions and finite coordinates, normalizes cosine vectors and preserves Euclidean magnitudes. Cosine requires nonzero length. A provider accepting protected text or derived vectors must explicitly opt in using `SupportsProtectedInput`. Keep those inputs local. The same opt-in applies to ordered indexes over protected values. Read [protected index requirements](storage-text-search.md#search-protected-fields-deliberately) before enabling them.

## Ranking and order

The default is unranked. The engine merges by authorized record identity, retains all matching evidence and applies Boolean membership. A registered `IMultiIndexRanker.Score` receives the surviving match lists once. It must return one finite score per input in the same sequence. Higher scores win. Equal scores use the private record key. The ranker cannot add records or replace a branch's native rank.

For ordinary ordered browsing, the engine supplies the [ordering provider](../Idb.Libraries/Abstraction/Services/Indexes/OrderedPageIndexes.cs) with a comparer for the full tuple, including null placement, direction and the final unique key. Populate a fresh layout privately. Once published, updates run under the owner's mutation lock. `SeekAfter` must skip the previously delivered tuple and start at the next greater tuple using that comparer. Never advance past the page's last delivered match just because a lookahead found another row.

The built-in provider builds a tree on first use of an order. It captures immutable row handles under a read lock and populates the tree outside the lock. A writer that changes the inventory during that build makes the result stale. A store keeps up to eight distinct order layouts. Branches with the same field sequence, direction and null placement share a layout. A positional layout can also serve a seek. When the cache fills, admission evicts the oldest layout outside the current request. A new layout adds memory and write cost. The first use can cost much more than the subsequent seek.

## Supply a physical cursor

Index policies use [`IIndexPageStrategy`](../Idb.Libraries/Abstraction/Services/Queries/IndexPagination.cs). Register one with `services.AddKeyedSingleton<IIndexPageStrategy, MyStrategy>("catalogue")`, then target a declared mode with [`Use` or `Prefer`](pagination-strategies.md#register-defaults). Check `IndexPageRequest.Available` and select exactly one advertised access path. Return null to decline. Only native delivery accepts a batch size, from 1 through the request's page limit.

For [native cursors](../Idb.Libraries/Abstraction/Services/Indexes/IndexCursors.cs), the factory implements `IIndexCursorCapabilities` and reports support for the contract, property and mode. Every affected column must implement its advertised operation.

* A scalar `IPagedPropertyIndex` accepts the normalized value. Return every matching physical key exactly once. The store holds the index read lock. Avoid network I/O and callbacks into the repository during a read.
* A vector `IPagedVectorIndex` receives the eligible population and original nearest limit once. Return one best-first sequence, with ordinal ties, and report total distance evaluations. Each read continues that selection. Apply precision requirements to the entire query.
* `Read` returns up to the requested count. An empty batch means exhaustion. A short nonempty batch can be followed by another. The engine disposes the cursor on completion, cancellation or failure. No cursor survives into an application bookmark. [Provider tests](../InterfaceDb.Tests/QueryPageTests.Cursors.cs) cover short reads, invalid output and disposal.

An optional [`IPositionalPageIndexFactory`](../Idb.Libraries/Abstraction/Services/Indexes/PositionIndexes.cs) creates a counted order supporting `LowerBound` and `ReadFrom`. Ranks start at zero. Both operations must seek directly. Implement `IReverseOrderedPageIndex.SeekBefore` to support reverse seeks in decreasing order, excluding the supplied tuple. A forward-only seek supplies no Previous token. The managed provider uses a balanced tree with subtree sizes for rank and contiguous ranges. It upgrades an existing order instead of maintaining duplicate layouts.

## Choose one strategy

The [planning contracts](../Idb.Libraries/Abstraction/Services/Queries/QueryPlanning.cs) separate a reusable `QueryShape` from a `PageRequest` with fresh limits and selectivity. The engine checks every strategy's proposed traversal and response bound. It rejects a plan that would violate a requested consistency level. A strategy can decline by returning null. [Index and final rules](pagination-strategies.md) are independent. The final strategy chooses one of five supported traversals. It may reduce a sequential response size or [supply its own boundaries](pagination-strategies.md#replace-the-final-strategy) on a completed selection.

```csharp
public sealed class CompactSearchPages : IPageStrategy
{
    public string Name => "compact-search";
    public string Version => "1";

    public PageDelivery? Plan(PageRequest request) =>
        request.Shape.Branches > 0 && request.Shape.Consistency != PageConsistency.Live
            ? new PageDelivery(PageTraversal.RetainedResults, Math.Min(25, request.PageSize))
            : null;
}
```

Register this class with `services.AddKeyedSingleton<IPageStrategy, CompactSearchPages>("catalogue")` before building the service provider. The resolver sees keyed strategies first, then global strategies, then the built-ins. Last registration wins within each tier for a given name. A compatible preferred strategy takes priority. On resume the original strategy and version must still match. Override `Version` when provider behaviour changes. Use `AllowAutomatic = false` for opt-in providers. A compatible explicit `Use` bypasses the resolver. The default resolver respects provider preferences and fresh estimates.

* **Ordered seek** can stop after finding one extra qualifying row. Filters can still require many key examinations. A full sort layout is required even when the visible sort values tie.
* **Retained results** select once, merge, sort and remember references and evidence. Later pages recheck the view or stored revisions. No query embedding or global ranking is repeated.
* **Positional** selects by matching rank. **Offset** scans a bounded prefix. **Sparse checkpoints** keep periodic boundaries and a view stamp. See [selection thresholds and trade-offs](pagination-strategies.md#how-automatic-selection-works).
* **Automatic selection** can use retained scalar postings on an initialized embedded index with at least 512 rows. The estimate must fit the smallest of 512 candidates, the requested candidate limit and one sixteenth of the indexed rows. This trades temporary memory for fewer key examinations. Explicit live browsing requires a live traversal.

## Scope and bookmark budgets

Use `IQueryAccessScope.GetCurrentAsync` to supply stable identifiers for the principal and store, and a revision for relevant application policy. Change the revision when visibility or permissions change. These values further bind the bookmark. Continue enforcing access on the repository and host. The scope service alone never filters records or grants access.

The built-in store authenticates an opaque random window ID and position with a process-local key. The server or application retains the query binding, authorized references and evidence, or the last ordered tuple for a seek. The token contains no predicate, account, raw record key or lease credential. Keep the repository instance and process available across clicks. A node restart requires a fresh query even with an alternative window store.

| Default limit | Hits or boundaries | Estimated resident bytes | Concurrent windows |
| --- | ---: | ---: | ---: |
| Result | 50,000 | 16 MiB | 1 |
| Principal | 100,000 | 32 MiB | 64 |
| Store | 250,000 | 64 MiB | 256 |
| Global within this window service | 500,000 | 128 MiB | 1,024 |

[`PageWindowLimits`](../Idb.Libraries/Abstraction/Services/Queries/PageWindows.cs) also sets absolute lifetime, two minutes by default. The built-in store rejects an individual result that cannot fit and evicts least-recently-used bookmarks when a shared limit fills. A retained search with multiple pages needs one window. A live seek stores up to two boundary tuples per navigable page. Positional and offset bookmarks share a small window. Sparse checkpoints store anchors, and custom partitions retain one end position per page. A terminal page can still have a Previous token. A page with neither direction available creates no window. Existing bookmarks remain available for retry until expiry, eviction or disposal, including after a client reaches the end. Cancelling a read does not consume the incoming bookmark.

`MemoryPageWindowStore.Statistics` reports current windows, hits, estimated bytes, evictions and expirations. Byte estimates cover retained state. They exclude indexes, application objects, transport buffers and peak selection memory. A custom store must enforce its own ownership, concurrency, expiry and resource limits. Preserve the opaque window instance for a valid lookup.

## Where a page runs

| Path | First request | Continuation |
| --- | --- | --- |
| Embedded, isolated index | Seek, select by rank, scan a bounded offset, build checkpoints or retain matches | Follow the ordering boundary or rank, verify checkpoint publication or load retained members |
| Trusted TCP | A supported indexed eligibility predicate can run on the host. The client performs text and vector selection. | Reauthorize, fetch requested record IDs and check revisions |
| Plain TCP with a compatible change feed | Maintain one eligible client index shape, refreshing it from the authorized inventory | Reuse the retained selection and fetch the requested members |
| Opaque or projected TCP | Build from a bounded authorized snapshot on the client. Some paths must decode every visible item. Validate projected fields for filters, ordering and search. | Require the same authorized view and saved revisions |
| Local-first and remote-first | Reconcile first. A synchronized local index can use a mask excluding tombstones. Otherwise use a bounded application snapshot. | Read application identities through the composition and verify revisions |

Wire frames, change-feed cursors and application pages have separate limits. One application response can span multiple frames. A small page can still require a full initial snapshot. For TCP registered through DI, register the factories with the repository's service key. Direct TCP options and managed repository models also accept `Embeddings`, `EmbeddingResolver`, `VectorIndexes` and `Ranker`. Managed local providers can register services in their cache composition root. [Network details](tcp-repository.md) · [Local and remote repositories](local-remote-repositories.md)

## Read the diagnostics

Inspect `page.Diagnostics` during development. Avoid logging query values, entity bodies or tokens.

| Fields | Interpretation |
| --- | --- |
| `Location`, `Strategy`, `Traversal`, `Reason`, `Indexes` | Execution site, chosen traversal, reason and relevant index names |
| `IndexStrategies`, `CombinedFallback` | Explicit input rules, batches, declined preferences and whether the final choice fell back. Unconfigured inputs use the planner. |
| `CheckpointCount`, `SkippedMatches` | Stored sparse boundaries and matching rows passed over during this traversal. Keys rejected by the filter can add work. |
| `Consistency`, `Precision`, `Resumed` | Actual guarantee, vector precision when applicable, and whether a bookmark was used |
| `OrderedIndexBuildRows`, `KeysExamined`, `RowsRead`, `Candidates` | Cold layout construction, key visits, index rows read and candidate work. Multiple branches and lookahead can count more than the number returned. |
| `ModelCalls`, `QueryEmbeddingCalls`, `DistanceEvaluations`, `RankerCalls` | Total observed embedding calls including document work, query embeddings, provider-reported distances and combined rankings |
| `EntitiesHydrated`, `Frames`, `BytesTransferred` | Observed materialization and InterfaceDB frame traffic in both directions. Frame bytes exclude TLS and lower-level network overhead. |
| `RetainedBytes` | Estimated bytes for the returned boundary or retained window. A shared window is counted again on resume. Do not sum these values across pages. |
| `PlanCacheHit`, `Plans`, `TemplateHits`, `TemplateMisses`, `TemplateCompilations`, `TemplateEvictions` | Structural plan reuse, cumulative plan cache statistics and per-request predicate template activity |

Three independent lifetimes matter. A compiled predicate template can run with fresh parameters. A structural query plan can reuse projected index requirements, ordering and the Boolean merge program. A result window can serve only a validated continuation for its original search. The first two contain no retained result rows, access grants or caller closures. The default plan cache admits up to 256 shapes and evicts the oldest on admission.

To measure a change, separate cold construction from warm requests. Compare identical records and native ranks, selective and broad filters, shallow and deep pages, one-page abandonment and complete traversals. Record allocations, retained bytes, writer delay and latency percentiles. Check frame counts separately from item counts. The [historical database comparisons](performance-results.md) predate these APIs.

[Paging examples](query-pages.md) · [Scalar planning](query-planning.md) · [All documentation](README.md)
