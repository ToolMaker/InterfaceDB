<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Find an order faster

[InterfaceDB](../../README.md) › [Getting started](getting-started.md)

Use the order number when you know it. If your question involves a customer as well, go straight to the [two-store example](links.md).

## Index one property

Save [OrdersIndex.cs](../examples/OrdersIndex.cs) in a **new folder** and run the command below. To edit your own copy of the starter instead, keep the file name `Orders.cs` and use `dotnet run --file Orders.cs` after you make the changes.

```powershell
dotnet run --file OrdersIndex.cs
```

Choose this exact index on `IOrder.Number`. In this walkthrough, use `SearchFirstAsync` in both lookups.

```csharp
[SearchIndex(SearchIndexMode.Exact)]
string Number { get; set; }
```

```csharp
var order = await orders.SearchFirstAsync(o => o.Number == "A104");
```

Run the file twice. The result stays `A104 is Packed`. The expression makes the exact index available to the planner. In preview.25 both `QueryFirstAsync` and `SearchFirstAsync` require [indexed filter properties](../indexed-filters.md). Inspect a plan before assuming which index ran.

## Add only the indexes the application needs

Use exact for a status, range for a price and appropriate text modes for prefix, suffix or substring. Ordinal prefix and suffix comparisons can use their matching indexes. Keep the comparison semantics the app needs. By default, encrypted fields stay out of ordinary indexes. In preview.25, [indexing protected fields](../storage-text-search.md#search-protected-fields-deliberately) requires explicit consent on that property.

## Find words or similar descriptions in a source build

Use `Contains` for characters inside a word, `FullText` for normalized words and `Vector` for the nearest descriptions. In the [catalogue walkthrough](source-catalogue.md), one product matches all three requested searches. Its match evidence explains each result. For one screen at a time, see [page a query](../query-pages.md). For one bounded stream with local grouping and dictionary helpers, see [filters and groups](../storage-text-search.md#query-once).

## Link two contracts

An order can keep its customer number while `ICustomer` stores today’s region. [Declare the link on the interface or register it through DI](../relationships.md#declare-a-relationship-on-the-interface). Both local stores keep their own records and revisions. Use `WhereRelatedAsync` to return qualifying orders or `JoinAsync` to return pairs. A normal read of one order does not automatically load the other store.

## What would you like to do next?

- [Inspect the local plan](../indexes.md#check-what-a-search-can-do)
- [Link an order to a customer](links.md)
- [Change an existing index](../indexes.md#change-an-index-on-an-existing-store)
- [Choose a restart checkpoint](../local-search-indexes.md)
- [Replace the algorithm or memory store](../indexes.md#replace-one-part-at-a-time-with-di)
- [Choose fields for server search](../tcp-repository.md#server-side-search)
- [Measure index reuse](../tcp-projected-index-reuse.md)

---

[Choose another topic](topics.md) · [Getting started](getting-started.md) · [Compare features](../../README.md#compare-features)
