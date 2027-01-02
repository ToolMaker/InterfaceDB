<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Indexed filters and client-side refinement

These rules apply to the current source build. The published preview.24 API predates them.

Declare the values that can be used to select rows. This example indexes the score and leaves the note available to the caller.

```csharp
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;

public interface IPlayer : IStoredContract<IPlayer>
{
    [SearchIndex] int Score { get; set; }
    string Note { get; set; }
}
```

Given an injected `IRepository<IPlayer> players`, put the indexed condition inside the repository call. Apply any application-specific checks to the returned stream.

```csharp
var candidates = players.QueryManyAsync(p => p.Score >= 50, cancellationToken);
var finalists = candidates.Where(p => p.Note == "finalist");

await foreach (var player in finalists.WithCancellation(cancellationToken))
    Console.WriteLine(player.Score);
```

The second predicate runs in the consuming .NET process as rows arrive. It can use a delegate, an unindexed field or application code. Embedded applications have the same boundary in one process. Over TCP the second predicate never goes to the host. Each candidate must already contain the permitted data the caller needs.

If you need the first finalist, apply `FirstOrDefaultAsync(cancellationToken)` **after** `Where`. The first player who meets the score threshold could have a different note. To evaluate a condition such as `Score >= 50 || Note == "finalist"`, an initial score filter alone would lose low-scoring finalists. Index both fields or deliberately start with `QueryManyAsync(static _ => true, cancellationToken)` and apply the complete condition locally. That can transfer every visible row, subject to the configured limits.

## What the engine accepts

- Both `Query*` and `Search*` take expression trees. The same rule applies to the index manager and its plan explanations, relationship source and target filters, and notification filters. Notification handlers and LINQ on returned rows are ordinary application code.
- Every row property or field read by the expression must be in the [declared search catalog](indexes.md), including both sides of `&&` and `||`. Captured scalar parameters do not need indexes. A scalar operation such as `p.Name.Length` requires an index on `Name`.
- A type-level `[SearchIndex]` covers eligible scalar members. An explicit property declaration opens a nested object for indexing. Select an indexed leaf. `[NotSearchIndexed]`, collections and private relationship indexes do not provide general-purpose filter indexes. Encrypted fields require [explicit opt-in](storage-text-search.md#search-protected-fields-deliberately). A word-only or vector-only index cannot supply scalar predicates.
- An inherited, unambiguous interface property or its real implementing getter can use the contract declaration. A different property that hides it needs its own declaration. A typed query can also use indexes declared on that implementation.
- Constant filters and existing storage-key or physical-ID lookups remain available. A filter that passes a whole row to a helper cannot be checked. Move that helper to `Where`.

An accepted filter can still require a scan. The [planner](query-planning.md) chooses a safe way to get candidates based on operator, mode, selectivity and provider capabilities. A [TCP host](tcp-repository.md#server-side-search) must also enable search for the alias. Indexing never grants read access.

## IDE, build and runtime

The InterfaceDB package includes a C# analyzer. **IDB006** identifies an unindexed member and **IDB007** identifies an opaque use of the row. For example, `players.QueryManyAsync(p => p.Score >= 50 && p.Note == "finalist")` reports IDB006 on `Note`. Moving the second term to the response, as above, fixes it without growing the index.

**IDB008** warns about searchable derivatives of an explicitly indexed encrypted property. **IDB009** rejects selectors that request a missing mode on `MultiIndexQuery<T>` or a [search expression](query-pages.md#filter-before-choosing-neighbours). The analyzer also checks page filters, visible branch lambdas and `QueryOrder<T>` selectors. A property declared on an interface must map to the actual implementation getter. The [typed search guide](storage-text-search.md) explains how to apply one required filter to all branches and how to refine the resulting page on the client.

**IDB010** concerns [generated edit setters](unchanged-saves.md#boolean-tracking-and-generated-properties). A custom property keeps its own logic. Apply `[TrackedProperty]` to an unimplemented partial get/set declaration in a partial class.

Inline predicates and directly resolvable expression initializers are checked during compilation. Dynamic expressions, other languages and callers with analyzers disabled still encounter runtime validation. An invalid filter throws `ArgumentException` before the built-in engine evaluates it, even if the store is empty. Custom implementations can call `SearchIndexMetadata.ValidateFilter<TContract, TRow>(predicate)` from `InterfaceDB.Engine.Indexes`.

Inside this checkout, `Directory.Build.targets` loads the analyzer in C# projects with source references. A separate application outside this checkout that references the source projects directly needs its own analyzer reference. Add this to the **consuming** project and adjust the path to match the checkout.

```xml
<ProjectReference Include="../Idb.FilterAnalyzer/Idb.FilterAnalyzer.csproj"
                  OutputItemType="Analyzer" ReferenceOutputAssembly="false" PrivateAssets="all" />
```

## Upgrading callers and providers

Rebuild dependent projects together. The predicate overloads on `IRepository<T>` and `IIndexManager<T>` have changed from `Func<T, bool>` to `Expression<Func<T, bool>>`. Update implementations, wrappers and mocks. Inline lambdas using supported syntax and indexed fields usually need no change. Keep reusable database predicates as expression trees. Apply existing compiled delegates directly to the response with `Where`. Wrapping a compiled delegate in `row => oldPredicate(row)` hides its reads and is rejected.

Adding an index changes the catalog and can affect startup, storage size, write costs and deployed manifest compatibility. Check the [index lifecycle](local-search-indexes.md) and update compatible clients and hosts together. A [local and remote repository](local-remote-repositories.md) uses these same rules while it reconciles the two endpoints.
