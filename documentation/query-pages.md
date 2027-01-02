<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Page a query

[Current source](current-source.md) › [Runnable catalogue](guide/source-catalogue.md) · [Providers and limits](query-providers.md) · [Choose a strategy](pagination-strategies.md)

Use `QueryPageAsync` for a list with **Next**, **Previous** or page numbers. Pass the same query with `NextToken` or `PreviousToken` to move in that direction. Stop when the corresponding token is null, even on a full page. The response has no automatic total count.

These APIs are in the source checkout. The published preview.24 walkthrough uses its own [query examples](guide/search.md). Run the [catalogue program](examples/SourceCatalogue/Program.cs) to try these examples in memory.

| What the screen needs | Request on `IRepository<IProduct>` | Result after `await` |
| --- | --- | --- |
| One list matching an indexed condition | `QueryPageAsync(p => p.Price < 1000)` | `IPage<IProduct>` |
| One list matching a search or Boolean combination | `QueryPageAsync(filter: eligible, match: expression)` | `IPage<IProduct>` |
| Jump directly to a numbered page | `QueryPageAsync(pageSize: 20, pageNumber: 50, order: order)` | `IPage<IProduct>` |
| One combined list and separate views for each search | `QueryPageAsync(filter: eligible, branches: searches)` | `IMultiIndexPage<IProduct>` |
| A first match, a unique match or an unpaged stream | [Existing query operations](#when-you-need-no-pages) | The original single-object or stream type |

## Browse by price

The examples use the catalogue's `IProduct`, `products` repository and `DemoModel`. Import `System.Linq.Expressions`, `InterfaceDB.Repositories` and `InterfaceDB.Engine.Indexes`. The [contract](examples/SourceCatalogue/Program.cs) indexes `Code`, `Category` and `Price`. Its `Description` supports exact, full-text and vector search.

```csharp
Expression<Func<IProduct, bool>> eligible =
    p => p.Category == "Electronics" && p.Price < 25_000;
var order = QueryOrder<IProduct>.By(p => p.Price).ThenBy(p => p.Code);

string? next = null;
do
{
    IPage<IProduct> page = await products.QueryPageAsync(
        eligible, pageSize: 2, continuation: next, order: order);

    foreach (var product in page.Items)
        Console.WriteLine($"{product.Code} costs {product.Price}");

    next = page.NextToken;
}
while (next is not null);
```

This prints D and A, then B and C. On the second page, use `continuation: page.PreviousToken` with the same order and page size to go back. Disable each button when its token is null. Passing a null token starts a fresh search. `HasMore` means exactly `NextToken is not null`.

For numbered navigation start with `pageNumber: 1`. You can [jump straight to page 50](pagination-strategies.md#go-straight-to-a-page). A seek bookmark carries an ordering boundary, so a fresh numbered request is needed to switch from seek to absolute positions. Use [`pagination:` rules](pagination-strategies.md#choose-five-indexes-in-one-query) to override an index or the combined result for one query.

Use up to eight distinct direct scalar index properties. For example, `QueryOrder<IProduct>.By(p => p.Price, descending: true, nullsLast: true)` places the highest price first. Strings use ordinal comparison. Direction and null placement are independent. A private unique record key breaks ties, including between different implementations with the same business ID. An unsorted ordinary query uses that key alone. A new embedded order costs a one-time index build and then adds write maintenance while resident.

## Filter before choosing neighbours

Use `filter` to describe which records qualify. Omit it to search everything the caller can read. Use `match` for one expression over that population.

```csharp
IPage<IProduct> nearest = await products.QueryPageAsync(
    filter: eligible,
    match: p => p.Description.SimilarTo("portable computer", 2),
    pageSize: 1);

var item = nearest.Items[0];
var match = nearest.Evidence[0].Matches.Single();
Console.WriteLine($"{item.Code} is number {match.NativeRank} by {match.Metric}");
```

Here the two nearest eligible records are A and B. A page of one returns A first. The next request uses the **same two** as its nearest limit and returns B. The cheaper laptop stand and the expensive laptop cannot take either place. A vector query on a property that also has a full-text index runs only the requested vector search. A scalar or word query needs no query embedding.

```csharp
IPage<IProduct> both = await products.QueryPageAsync(
    filter: eligible,
    match: p => p.Description.SimilarTo("portable computer", 2)
             && p.Description.FullText("gaming"));
```

Each clause evaluates against the same eligible products. The word matches B, C and D. Changing the operator changes which records survive.

| Expression | Result in the catalogue |
| --- | --- |
| `vector && words` | B |
| `vector \|\| words` | A, B, C and D |
| `vector ^ words` | A, C and D |

The intersection returns **B**. C is outside the two nearest neighbours even though it matches the word. Ordinary C# grouping and precedence apply. Parentheses do not change the result type.

* `SimilarTo(text)` requests ten neighbours. Supply a second positional argument to change that number. A registered [embedding model](storage-text-search.md#register-an-embedding-model) and a vector index are required.
* `FullText(text)` requires all normalized words. Use `FullText(text, WordMatch.Any)` for any word or `FullText("gam*")` for a word prefix. [Word matching rules](storage-text-search.md#words-and-filters)
* An indexed non-null equality such as `p.Code == "B"` in a mixed expression contributes an exact match. In `filter` it restricts eligibility for every clause. Put ranges and other shared conditions in `filter`. The engine never guesses which condition to move inside a nearest-neighbour search.
* A plain scalar predicate on its own is an ordinary filter. If `filter` is already supplied, a separate scalar `match` must be a single exact equality. Combine other scalar conditions in the filter.
* Keep search markers in the repository expression. Calling them on an object, compiling them into a delegate or placing them in `filter` fails. Use direct indexed properties and simple constants or captured scalar variables. Compute application-specific values before creating the expression. Arbitrary callbacks, negated search clauses and unindexed row members are unsupported.

## Show groups on the same page

Pass an array of independent expressions. Each entry must be one exact equality, one full-text clause or one vector clause. The array can repeat modes. A single entry still returns a grouped page.

```csharp
Expression<Func<IProduct, bool>>[] searches = [
    p => p.Description.SimilarTo("portable computer", 2),
    p => p.Description.FullText("gaming")
];
var byCode = QueryOrder<IProduct>.By(p => p.Code);

IMultiIndexPage<IProduct> first = await products.QueryPageAsync(
    filter: eligible, branches: searches, order: byCode, pageSize: 2);

if (first.NextToken is { } token)
{
    IMultiIndexPage<IProduct> second = await products.QueryPageAsync(
        filter: eligible, branches: searches, order: byCode,
        pageSize: 2, continuation: token);
    Console.WriteLine(second.Vector.Count); // 0
}
```

| Page | `Combined` or `Items` | `Vector` and `Branch(0)` | `FullText` and `Branch(1)` | `HasMore` |
| --- | --- | --- | --- | --- |
| 1 | A, B | A, B | B | true |
| 2 | C, D | Empty | C, D | false |

The combined result determines **one page boundary**. B is the same object in every view on page one. Each mode contains a product at most once. For repeated modes use `Branch(ordinal)` to inspect each clause separately. The ordinal starts at zero. A group may be empty while another page is available. Filtering a view locally cannot fetch replacement rows.

```csharp
var wordsOnThisPage = first.ToSingleCollection(exclude: SearchIndexMode.Vector);
var byCodeOnThisPage = first.ToDictionary(p => p.Code, include: SearchIndexMode.FullText);
```

Both examples keep B because its word match survives. Both reuse the same entity reference without another query. Include or exclude `Exact`, `FullText` and `Vector`, individually or combined with bitwise OR. Exclusion wins. Supply a unique application key for a dictionary. Use `first.Vector` for native ordering and `ToSingleCollection(include: SearchIndexMode.Vector)` to preserve combined order.

`Evidence[i]` describes `Items[i]`. Each match records the clause number, property and mode. Vector matches also provide native score, metric and one-based rank within the original nearest set. Higher cosine similarity wins. Lower Euclidean distance wins. Plain scalar pages have empty match lists. These details stay on the response.

Without a ranker, the first matching clause determines combined order, then its native order and the private tie-breaker. An [optional ranker](query-providers.md#ranking-and-order) can set aggregate `Score` and `Rank`. Otherwise both are null. A supplied sort overrides display order. A vector branch keeps its own nearest order within the page. Native and aggregate ranks can therefore differ from the row number on screen.

## Choose what happens when data changes

| `consistency` | Behaviour |
| --- | --- |
| `PageConsistency.Automatic` | Default. Chooses among ordered seek, direct rank, retained results and sparse checkpoints. A new request can select a different strategy as the data or available order changes. Check `page.Diagnostics.Consistency`. |
| `PageConsistency.Live` | Reads the current committed order. Seek resumes at a tuple. Position and explicit offset follow the current rank. Inserts, deletes and edits can move records between pages. Prefer an immutable sort. Compatible exact and word searches can seek. Multiple clauses require explicit order. Vectors, aggregate ranking and views without an ordered cursor cannot provide live pages. |
| `PageConsistency.Stable` | Keeps the selection and evidence or validates sparse checkpoints against the original publication. Subsequent reads must still match the committed view or recorded revisions. Even an unrelated write can invalidate an embedded window. Restart on stale state. |

A stable token is a short-lived bookmark. It cannot guarantee a long-running export. The built-in store keeps bookmarks in the same process and repository instance for **at most two minutes** by default. The clock starts when a window is created. Replaying it does not extend that window's deadline. A new TCP connection on the same repository is fine. A new repository, process restart, node switch, access change or eviction can require a restart. No TCP lease, database lock or transaction stays open between requests.

Built-in strategies allow a different `pageSize` on resume. Keep the size fixed for symmetric Previous navigation or an application-defined partition. Keep the contract, caller, store, eligibility, search values, branch sequence, nearest limits, ordering, consistency, precision and candidate limit the same. Changes to a relevant provider, policy, model or ranker can invalidate the token. Never edit or log tokens. Reauthorize each request. Applications with extra tenant or policy boundaries should register [a current access scope](query-providers.md#scope-and-bookmark-budgets).

## When you need no pages

```csharp
var firstWordMatch = await products.QueryFirstAsync(
    p => p.Description.FullText("gaming"));
var nearestOne = await products.QuerySingleAsync(
    p => p.Description.SimilarTo("gaming notebook", 1));
var words = products.QueryManyAsync(p => p.Description.FullText("gaming"));
await foreach (var product in words.Where(p => p.Note == "Display model"))
    Console.WriteLine(product.Code);
```

`QueryAsync`, `QueryFirstAsync` and `SearchFirstAsync` preserve the first-match contract. `QuerySingleAsync` requires exactly one result. `QuerySingleOrDefaultAsync` permits zero. Both detect a second match. With one unranked vector clause, the engine only needs the best record for `First` and up to two for `Single`. Combining clauses or ranking can require the whole requested set. A nearest limit of one deliberately restricts the set first. It cannot tell you whether other eligible products exist. `QueryManyAsync` and `SearchManyAsync` retain stream semantics. Marker expressions still require bounded selection. Direct operations create no continuation.

Use [`SearchIndexesAsync`](storage-text-search.md#query-once) for the existing `MultiIndexQuery<T>` stream with match wrappers, `Offset`, `Limit` and the [local grouping and dictionary helpers](storage-text-search.md#return-just-the-entities). Each enumeration selects again. `QueryPageAsync` rejects every nonzero offset. Use one-based `pageNumber` for direct jumps. The [offset traversal](pagination-strategies.md#pick-the-final-strategy) is an explicit execution strategy for a numbered page.

## Query a concrete implementation

```csharp
IPage<Product> concrete = await products.QueryPageAsync<Product>(
    filter: p => p.Price < 25_000,
    match: p => p.Description.FullText("gaming"));
```

The type restriction applies before nearest selection. Contract properties are resolved through the getter the class implements. A same-named shadow property cannot inherit another getter's permission. An isolated embedded store can also use a sealed implementation's own scalar indexes for eligibility. Put all members of that filter on the same implementation index. Use mapped contract properties for ordering and result clauses. Projected, TCP and composed repositories can decline class-only indexes. For portable queries, declare indexed properties on the stored interface.

## Limits and recovery

[Self-healing](indexes.md#what-happens-to-a-stale-match) may repeat a new page selection once if a verified deletion would leave a gap in the top matches. The replacement page supplies its own continuation. Existing bookmarks are never redirected to a different result set.

| Condition | Application action |
| --- | --- |
| Invalid request or missing index | Correct the expression or bounds. Expect `ArgumentException` or `ArgumentOutOfRangeException`. Check [IDE diagnostics](indexed-filters.md#ide-build-and-runtime). |
| Unsupported provider, mode or live order | Handle `NotSupportedException`. Choose a compatible explicit query before starting again. A stale model may require an index rebuild. |
| Expired, invalid, incompatible or stale bookmark | Inspect `QueryContinuationException.Failure`. Discard the affected navigation history. Offer a visible restart so the user knows the result can change. |
| Denied access | Stop and handle `UnauthorizedAccessException` or the provider's access error. A bookmark cannot grant permission. |
| Candidate, snapshot or retention budget exhausted | Handle `QueryBudgetExceededException`. Narrow the population. Reducing the displayed page size does not reduce the cost of finding the nearest 100. Transport limits can also reject an oversized record. |
| Invalid provider output | `InvalidDataException` can indicate an ineligible or duplicated result, invalid score or missing row. Investigate the provider. |
| Cancellation | Pass `cancellationToken: token`. Observe `OperationCanceledException`. A previously issued bookmark remains subject to its normal expiry. |

The source defaults to 100 items per page, with a valid range of 1–10,000. Use 1–16 branches or search clauses. Each vector clause accepts 1–4,096 neighbours. `maximumCandidates` defaults to 10,000 and accepts 1–1,000,000. Each nearest limit must fit. A strategy can return a shorter page. Numbered navigation requires a positive `pageNumber` and a representable fixed-width range. Invalid numbers raise `ArgumentOutOfRangeException`. A strategy that caps the requested size cannot be forced for a fixed-width numbered query. The query expression has a 512-node limit. See [retention quotas and diagnostics](query-providers.md#scope-and-bookmark-budgets) for independent resource limits.

[Run the catalogue](guide/source-catalogue.md) · [How providers execute a page](query-providers.md) · [All documentation](README.md)
