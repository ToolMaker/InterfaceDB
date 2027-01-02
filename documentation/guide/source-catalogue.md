<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Save, edit and search a product catalogue

[Documentation](../README.md) › [Current source](../current-source.md)

Use this walkthrough with the .NET 10 SDK and a checkout of InterfaceDB. For the preview.25 packages, follow the separate [order example](getting-started.md).

## Run it

From the repository root, run the [catalogue project](../examples/SourceCatalogue/SourceCatalogue.csproj). It uses an in-memory repository and a small, deterministic embedding example. Each run starts empty. You need no server, API key or model download.

To move the example into another solution, adjust **both** project references in [SourceCatalogue.csproj](../examples/SourceCatalogue/SourceCatalogue.csproj). The [analyzer project](../indexed-filters.md#ide-build-and-runtime) also supplies the generated implementations of `[TrackedProperty]` setters. The library reference alone cannot generate them.

```sh
dotnet run --project documentation/examples/SourceCatalogue -c Release
```

Expected output

```text
A costs 850. Clean save skipped = True
Display model = B
Combined = 4, exact = 1, words = 3, vector = 2
Nearest = A, B
Cheapest = D, A
Both searches = B
Page 1 = A, B, words = 1, vector = 2
Page 2 = C, D, words = 2, vector = 0
```

Open [Program.cs](../examples/SourceCatalogue/Program.cs) alongside this guide. The program checks the returned data as it goes. The snippets below show parts of that program.

## 1. Decide which questions the repository must answer

Declare the searchable properties on `IProduct`. Every implementation of the interface shares those declarations. Put `[TrackedProperty]` on the **implementation** when you want InterfaceDB to generate a setter that marks a pending edit.

The sealed partial `Product` class also uses [the `TrackedObject` attribute](../unchanged-saves.md#keeping-tracking-state-on-the-object) to keep its tracker with the instance. You can omit that attribute and still use `IsChanged`, `PersistChangesAsync` and `RejectChangesAsync`.

| Property | Declaration | Why |
| --- | --- | --- |
| `Code` | `Exact` | Find one product |
| `Category` | `Exact` and `Prefix` | Select a category or an ordinal prefix |
| `Price` | `Exact \| Range` | Apply a budget before choosing similar products |
| `Description` | `Exact \| FullText \| Vector` | Compare the whole value, look for words or rank by proximity |
| `Note` | None | Only the application uses it after a read |

An index has a memory and write cost. Declaring several modes lets the application choose among them. A word query does not automatically request a vector query. `SearchIndexMode.All` covers only the five scalar modes. See [choose a mode](../indexes.md#choose-modes-per-property).

## 2. Open a repository

```csharp
var services = new ServiceCollection();
services.AddKeyedSingleton<ITextEmbeddingProvider>("catalogue", new DemoModel());
services.AddMemoryRepository<IProduct>("catalogue");
await using var provider = services.BuildServiceProvider();
var products = provider.GetRequiredKeyedService<IRepository<IProduct>>("catalogue");
await products.InitializeAsync();
```

The key `"catalogue"` connects the model to this repository. The example maps a few known strings to two coordinates, so you can check the ordering by hand. A real application supplies a versioned [embedding provider](../storage-text-search.md#register-an-embedding-model) trained for its content. Keep the service provider alive while editing the records it returns.

## 3. Save one item and undo a later edit

```csharp
IProduct laptop = await products.SaveAsync(new Product("A", "Travel laptop", 900));
laptop.Price = 850;
var result = await laptop.PersistChangesAsync();
if (result.Exception is { } error) throw new InvalidOperationException("Save failed.", error);
laptop = result.Entity;
laptop.Price = 1;
laptop = await laptop.RejectChangesAsync();
var clean = await laptop.PersistChangesAsync();
```

The first save creates a record and returns a revision. Setting the price makes `laptop.IsChanged` true. The second save accepts 850. The default Boolean tracker can tell you that the price changed, but it does not remember 850. Rejecting the edit reads the saved product again. The last call sees a clean draft and returns `WasSkipped` without contacting the repository.

Keep the returned instance. A reload can return another writer's newer revision. A local skip cannot check for that. Use `products.SaveAsync(laptop)` when you require the repository's revision check even for an unchanged item. For local undo and custom tracking see [choosing a strategy](../unchanged-saves.md#choosing-a-strategy).

## 4. Filter in the right place

The example inserts five more products in a batch. Four products including A meet the two shared conditions. The laptop stand belongs to Accessories and the gaming laptop costs 30,000.

```csharp
var candidates = products.QueryManyAsync(p => p.Category == "Electronics" && p.Price < 25_000);
var display = await candidates.Where(p => p.Note == "Display model").SingleAsync();
```

The repository can inspect `Category` and `Price`. The application checks `Note` on the returned stream. Moving `Note` into the repository expression would produce [IDB006](../indexed-filters.md#ide-build-and-runtime). Applying a client filter after taking only one result could miss B.

## 5. Read the evidence behind a match

```csharp
var request = new MultiIndexQuery<IProduct>()
    .Where(p => p.Category == "Electronics" && p.Price < 25_000)
    .Exact(p => p.Description, "Gaming notebook")
    .FullText(p => p.Description, "gaming")
    .Vector(p => p.Description, "portable computer", nearest: 2);
var hits = await products.SearchIndexesAsync(request).ToGroupsAsync();
```

The shared filter runs before nearest-neighbour selection. The stand and the expensive laptop both have favourable coordinates. Neither can occupy one of the two places. The other clauses match independently.

| Product | Whole description | Word `gaming` | Two closest |
| --- | --- | --- | --- |
| A · Travel laptop | | | 1 |
| B · Gaming notebook | Yes | Yes | 2 |
| C · Gaming desktop | | Yes | |
| D · Gaming console | | Yes | |

B contributes three matches and appears **once** in `Combined`. Read `hit.Matches` for the clause numbers and native vector scores. The default combined order follows the clauses. Read `hits.Vector` for nearest-first order with this one vector clause.

```csharp
var textOnly = hits.ToSingleCollection(include: SearchIndexMode.FullText);
var byCode = hits.ToDictionary(p => p.Code);
```

Both helpers operate on the materialized groups. They reuse the same product instances. A custom dictionary key must be unique. To avoid executing the vector branch altogether, leave `.Vector(...)` out of the request.

## 6. Turn a search into a screen

The program first orders the eligible records by price and then code. The console and the travel laptop are the two cheapest. Next, it asks a different question. Which of the two nearest products also contains the word “gaming”?

```csharp
Expression<Func<IProduct, bool>> eligible =
    p => p.Category == "Electronics" && p.Price < 25_000;
IPage<IProduct> both = await products.QueryPageAsync(filter: eligible,
    match: p => p.Description.SimilarTo("portable computer", 2) && p.Description.FullText("gaming"));
```

Only B qualifies. Its vector rank is two. Its word match is separate evidence. Replacing `&&` with `||` gives four products in a single list. Use `branches` to see both searches separately on one screen.

```csharp
Expression<Func<IProduct, bool>>[] searches = [
    p => p.Description.SimilarTo("portable computer", 2),
    p => p.Description.FullText("gaming")
];
var order = QueryOrder<IProduct>.By(p => p.Code);
string? next = null;
do
{
    IMultiIndexPage<IProduct> page = await products.QueryPageAsync(
        filter: eligible, branches: searches, order: order, pageSize: 2, continuation: next);
    Console.WriteLine($"Words {page.FullText.Count}, vector {page.Vector.Count}");
    next = page.NextToken;
}
while (next is not null);
```

Page one has A and B. Both are vector hits. B also matches the word. Page two has C and D, both word hits. The empty vector view on that second page is correct. It cannot recruit two more neighbours. [Program.cs](../examples/SourceCatalogue/Program.cs) checks the shared B reference, both page boundaries and the absence of a second query embedding. On page one it also excludes vector evidence locally. B still qualifies by word. Editing B in the filtered list marks the very same object in the vector view as changed. Rejecting that edit reloads the original note. For a UI, use the corresponding Next or Previous token. See [paging, retries and data changes](../query-pages.md#choose-what-happens-when-data-changes).

## Try the five-index query

The program also checks `ConfigurePages` without extra console output. First it jumps directly to product E on page three of the full catalogue. Then it combines a category prefix and a price range with a code, word and vector search. The vector preference comes from DI. Four other choices apply to this request. The engine retains the combined A–D selection. Page two and the return to page one perform no additional nearest-neighbour selection. Compare the [five-index example](../pagination-strategies.md#choose-five-indexes-in-one-query) with the [automatic plan](../pagination-measurements.md#five-index-search).

## Try a change

* Replace `"gaming"` with `"gam*"` to match word prefixes. If you try `"aming"`, expect zero word hits and update the sample's expected counts. A fragment inside a word needs [substring search](../indexes.md#choose-modes-per-property).
* Change the tracker with `services.AddObjectChangeTracking<IProduct>(ChangeTrackingMode.Property, "catalogue")` before building the service provider. Reject can now restore the original scalar locally.
* For large strings, read [compression and lazy access](../storage-text-search.md#compression-and-lazy-access) before changing the contract. For data that must survive process exit, [choose a durable store](../current-source.md#storage-and-delivery).

[Current source reference](../current-source.md) · [All documentation](../README.md)
