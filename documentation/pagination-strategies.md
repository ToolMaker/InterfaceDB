<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Choose a pagination strategy

[Page a query](query-pages.md) · [Measured costs](pagination-measurements.md) · [Provider contracts](query-providers.md)

Start with `QueryPageAsync` and no extra registration. Use `pageNumber: 1` if the screen needs numbered jumps. Omit the number for a simple **Next** button. If the caller needs one item or a stream, use [the ordinary query methods](query-pages.md#when-you-need-no-pages). They bypass pagination entirely.

Two decisions determine the cost of a page.

1. **Each index** supplies matching records. An equality index might read a posting, a range might seek into an order, and a vector provider might stream neighbours in batches. A physical batch is private to that search.
2. **The engine** applies one page boundary to the final ordered result. It respects mandatory filters, eligibility before nearest-neighbour selection, Boolean grouping, duplicate removal and ranking. The application gets one set of bookmarks. `CombinedResults()` controls this step for ordinary and grouped queries.

For a page size of 20, five overlapping indexes can contribute to the same 20 records. Taking the first 20 from every index independently can lose valid results. In particular, `SimilarTo("portable computer", 100)` selects up to 100 eligible neighbours for the search. A 20-row page does not change that cut.

## Pick the final strategy

| Strategy | Use it for | Trade-off |
| --- | --- | --- |
| `OrderedSeekStrategy` | Live forward or backward browsing. Especially useful for a range or ordinal prefix ordered by its leading field. | Requires an isolated ordered view. No absolute rank in a seek bookmark. Sparse matches may require examining many keys. |
| `PositionalStrategy` | Live jumps to numbered pages of an unfiltered order or one contiguous interval on its first field. | Maintains subtree counts. Extra visibility masks, a different filter field, multiple branches, rankings and remote snapshots prevent direct rank selection. |
| `RetainedResultStrategy` | Stable browsing, rare postings, ranked unions, vectors and authorized remote results. | Selects and orders the bounded result once. A later request can reuse that work until the window expires or the view fails validation. Memory grows with matches and evidence. |
| `SparseCheckpointStrategy` | Repeated jumps in a stable, ordered result where retaining every match would be expensive. | The initial pass examines the order. By default it saves each 128th matching tuple. Resuming skips up to 127 eligible matches after the nearest checkpoint. Gaps can contain many more keys. |
| `OffsetStrategy` | A small, shallow live list where traversing from the beginning is acceptable. | Explicit choice. Re-examines the prefix on every call and enforces the candidate budget. A deep offset can be expensive. |

Offset and checkpoint positions belong to the **combined** result. Applying a skip to each input before merging would change which records qualify. A final strategy must also satisfy the requested [consistency](query-pages.md#choose-what-happens-when-data-changes). Live orders can move after a write. Stable windows can become stale.

## Go straight to a page

The [runnable catalogue](examples/SourceCatalogue/Program.cs) has six products. With two products per page, page three contains E and F.

```csharp
var byCode = QueryOrder<IProduct>.By(x => x.Code);
var page = await products.QueryPageAsync(pageSize: 2, order: byCode, pageNumber: 3);
if (page.PreviousToken is { } back)
{
    var previous = await products.QueryPageAsync(
        pageSize: 2, order: byCode, continuation: back);
    Console.WriteLine(previous.Items[0].Code); // C
}
```

Numbers start at one. For page 50 with 20 rows per page, a fixed-width strategy starts at matching position 980, counting from zero. No tokens for pages 2–49 are created. A request beyond the end returns an empty page without a next or previous token.

* To start a fresh jump, supply `pageNumber` without a token. A fresh ranked search repeats selection.
* To reuse a numbered, retained or checkpoint window, pass one of its tokens **and** the destination `pageNumber`. The number specifies the destination. Keep the same query and policy. For ordinary Next or Previous, pass the chosen token alone.
* A seek token identifies a boundary without a row number. Start a fresh numbered request without that token. To keep the original ranked selection, start with retention.
* Use a consistent page size for symmetric navigation. Fixed-width numbered queries require the full requested page size. A custom partitioner defines its own numbered boundaries and binds the size to the bookmark.
* A raw nonzero `offset:` is rejected by `QueryPageAsync`. The separate `MultiIndexQuery<T>` builder still has `Offset` and `Limit`.

## Register defaults

The examples use `InterfaceDB.Contracts`, `InterfaceDB.Engine.Indexes`, `InterfaceDB.Repositories` and `Microsoft.Extensions.DependencyInjection`. Register policies on the service collection before building the service provider. The built-in strategies are available without registration.

```csharp
services.ConfigurePagination(p =>
{
    p.Indexes().Auto();
    p.CombinedResults().Auto();
});

services.ConfigurePagination<IProduct>("catalogue", p =>
{
    p.Index(x => x.Description, SearchIndexMode.Vector).Prefer<NativeIndexStrategy>();
    p.CombinedResults().Prefer<RetainedResultStrategy>();
});
```

The first block states the automatic defaults explicitly. You can omit it. The second sets a policy for one keyed repository. In this example ordinary queries on that key will also prefer retention. Omit the `CombinedResults` line if only the vector preference is needed.

For a single application-wide choice, register `services.ConfigurePagination(p => p.CombinedResults().Use<RetainedResultStrategy>());`. This requires every affected query to support stable retention. Use `Prefer` for a default that can yield to an explicit live request. To replace how the engine picks among compatible final strategies, register an `IPaginationStrategyResolver` globally or for a repository key. A compatible `Use` or `Prefer` override takes priority over that resolver.

| Rule | Meaning |
| --- | --- |
| `Use<T>()` | Require the named implementation. If a capability, consistency guarantee or delivery size is incompatible, fail before returning a page. |
| `Prefer<T>()` | Try this implementation. On a declined or unavailable capability, let the planner select a compatible path. Errors during execution still surface. |
| `Auto()` | Clear a broader rule for this target and ask the planner. A registered strategy that permits automatic selection can still win. |

Rules apply in order of priority. A per-query rule wins, followed by a keyed contract rule, an unkeyed contract rule and a global rule. Within a tier, later registrations are consulted first. Within one registration, the specific property and mode win over a mode such as `p.Index(SearchIndexMode.Range)`, which wins over `p.Indexes()`. `CombinedResults()` is a separate target. A per-query override leaves the defaults intact.

## Choose five indexes in one query

This example uses the catalogue's prefix, range, exact, word and vector indexes. The custom choices illustrate the API. The [measurements](pagination-measurements.md#five-index-search) show why forcing every input can cost more than automatic planning.

```csharp
ValueTask<IMultiIndexPage<IProduct>> Search(string? token = null, int? number = null) =>
    products.QueryPageAsync(
        filter: p => p.Category.StartsWith("Elec", StringComparison.Ordinal) && p.Price < 25_000,
        branches: [
            p => p.Code == "C",
            p => p.Description.FullText("gaming"),
            p => p.Description.SimilarTo("portable computer", 2)
        ],
        order: QueryOrder<IProduct>.By(p => p.Code),
        pageSize: 2, continuation: token, pageNumber: number,
        pagination: p =>
        {
            p.Index(x => x.Category, SearchIndexMode.Prefix).Use<OrderedSeekStrategy>();
            p.Index(x => x.Price, SearchIndexMode.Range).Use<PositionalStrategy>();
            p.Index(x => x.Code, SearchIndexMode.Exact).Use<RetainedResultStrategy>();
            p.Index(x => x.Description, SearchIndexMode.FullText).Use<RetainedResultStrategy>();
            p.Index(x => x.Description, SearchIndexMode.Vector).Prefer<NativeIndexStrategy>();
            p.CombinedResults().Use<RetainedResultStrategy>();
        });

var first = await Search();
if (first.NextToken is { } bookmark)
{
    var second = await Search(bookmark, number: 2);
    Console.WriteLine(second.Exact.Single().Code); // C
    Console.WriteLine(second.Diagnostics.DistanceEvaluations); // 0
}
```

B matches both words and vectors. C matches the code and the word. Each appears once in `Combined`. The first page has A and B. The second has C and D. The vector view on page two is empty because only A and B belonged to the two nearest neighbours. The [catalogue program](examples/SourceCatalogue/Program.cs) moves the vector preference into DI and checks the same result.

## Match index capabilities to the search

Use this table to choose a starting point. [Compare the same final page with different index strategies](pagination-measurements.md#compare-index-strategies-with-the-same-final-page) before forcing an input.

| Input | Good first choice | Other supported choices |
| --- | --- | --- |
| Selective equality | Read the exact posting and retain a small selection. | Ordered seek or rank for a comparable scalar. A scalar provider can offer a native cursor. |
| Indexed range or ordinal prefix | Seek when the filter matches the leading sort. Use position for deep jumps within that interval. | Retain a small answer. A native scalar provider can deliver matching keys in batches. |
| Suffix or substring | Use the ordinary planner and verify its filter. A suffix is rarely contiguous in the forward display order. | Retained candidates or a native scalar cursor. A live final traversal can test each key in display order. |
| Full text | Keep selective word matches. For a common term and a useful display order, probe the matching keys as the order advances. | `OrderedSeekStrategy` or `RetainedResultStrategy`. Prefix expansion and the candidate budget still apply. |
| Vector | Select a fixed eligible top-`k` and retain it for the final result. | `NativeIndexStrategy` can consume batches from an index that advertises the capability. The built-in exact heap has no native cursor. |
| Several inputs with overlap | Let the planner narrow eligibility first. Retain globally ranked or vector results. | With a compatible explicit order and no global ranking or vectors, exact and word clauses can also be combined during a live walk. |

A per-index choice targets one direct indexed property and one declared `SearchIndexMode`. A repeated comparison can produce several input decisions. The first order property drives an independent sort when needed. Further properties only break ties. A concrete implementation query maps its getters to the stored contract. Implementation-only predicates keep their own isolated filtering path.

Direct comparisons, independent conjunctions and supported ordinal string calls can be used as eligibility constraints. The engine rechecks the full filter. It cannot turn one side of a scalar `||`, Boolean exclusive-or or negation into a mandatory restriction. An incompatible hard override on such a term fails. A preference can fall back while preserving the original grouping. Use `StringComparison.Ordinal` for prefix and suffix comparisons. A required per-query property rule must target an active input.

## How automatic selection works

The built-in policy checks capabilities and the requested consistency before applying these heuristics. Treat them as tunable defaults.

* A fresh unnumbered scalar query normally seeks. With at least 512 indexed rows, the planner can retain a selective posting if the estimate is at most the smallest of 512, `maximumCandidates` and one sixteenth of the indexed population. A standalone string call such as `Contains` or `EndsWith` stays on the ordinary seek path during automatic browsing. This avoids an extra pass to estimate the match count. Try retention for repeated reads of sparse substring or suffix matches.
* A numbered query uses rank when every row in its ordered interval qualifies. The managed provider constructs a counted tree on demand. A contiguous scalar seek can share that tree. Conflicting masks or additional filters prevent using raw rank.
* For a single ordinary full-text term with an explicit order and no extra filter, an isolated embedded index can test the current posting count. At least 512 rows, four pages of matches and a count within the candidate budget are required. The threshold is 75% of the population when the order needs building or one sixteenth when the order is ready. A qualifying term uses seek for browsing or sparse checkpoints for numbered jumps. Grouped, prefix and multi-term searches keep the conservative default.
* Other search clauses, vector selections, aggregate rankings and remote or reconciled snapshots normally retain a bounded result. A requested strategy, provider hint, resolver or different consistency can change the choice. An existing bookmark keeps the selected strategy.
* The default checkpoint stride is 128. To use a different stride, register `services.AddKeyedSingleton<IPageStrategy>("catalogue", new SparseCheckpointStrategy(64))` and select it through `CombinedResults()`. The supported range is 2–65,536 matching records.

Check `Diagnostics.Strategy`, `Traversal`, `Consistency` and `CombinedFallback` on the response. `IndexStrategies` reports explicit input decisions, including the property, mode, role, batches and `FellBack`. A declined preference is reported as `automatic` with `Access == IndexPageAccess.None`. An empty list means the engine was free to plan all inputs. An already retained result can resume with zero input batches.

## Replace the final strategy

Implement `IPageStrategy` to select a compatible traversal and limit. It can receive other services through its constructor. Setting `AllowAutomatic = false` keeps a provider available for explicit selection. To change **where pages end after a merge**, supply an `ICombinedPagePartitioner` with a retained delivery. A conventional fixed-size strategy needs no partitioner.

This example keeps adjacent records with the same number of matching clauses together, splitting a long group at the requested maximum. The order still comes from the query.

```csharp
public sealed class MatchSections(ICombinedPagePartitioner sections) : IPageStrategy
{
    public string Name => "match-sections";

    public PageDelivery? Plan(PageRequest request) =>
        request.Shape.Branches > 1 && request.Shape.Consistency != PageConsistency.Live
            ? new PageDelivery(PageTraversal.RetainedResults, request.PageSize)
              { Partitioner = sections, AllowAutomatic = false }
            : null;
}

public sealed class ByMatchCount : ICombinedPagePartitioner
{
    public IEnumerable<int> GetPageSizes(IReadOnlyList<PageEvidence> results,
        int maximumItems, CancellationToken cancellationToken)
    {
        for (int i = 0; i < results.Count;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int start = i++;
            while (i < results.Count && i - start < maximumItems &&
                   results[i].Matches.Count == results[start].Matches.Count)
                i++;
            yield return i - start;
        }
    }
}
```

Use this registration in the composition root to replace the final default for this repository. Other query shapes fall back to the planner because the custom provider declines them.

```csharp
services.AddSingleton<ICombinedPagePartitioner, ByMatchCount>();
services.AddKeyedSingleton<IPageStrategy, MatchSections>("catalogue");
services.ConfigurePagination<IProduct>("catalogue", p =>
    p.CombinedResults().Prefer<MatchSections>());
```

The partitioner receives ordered evidence after selection and ranking. It sees no record identities, revisions, entities or bookmark secrets. It must return one positive length per page, within the requested maximum, covering every item exactly once. Bad lengths fail before a page is published. The engine stores cumulative boundaries in the existing window. A jump uses those boundaries without reranking or running the partitioner again.

Custom partitioning adds a pass over the result and one integer per page, plus temporary evidence. Merely choosing a fixed size avoids that cost. Keep singleton implementations thread-safe. Change the strategy or partitioner's `Version` when semantics change. [Working tests for custom boundaries](../InterfaceDb.Tests/QueryPageTests.FinalPages.cs) · [Physical cursor contracts](query-providers.md#supply-a-physical-cursor) · [Measured timings](pagination-measurements.md)
