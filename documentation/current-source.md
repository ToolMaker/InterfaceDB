<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB preview.25 API guide

[Documentation](README.md) › [Run the catalogue](guide/source-catalogue.md) · [Upgrade a published application](current-runtime.md)

Use the [Orders example](guide/getting-started.md) with the preview.25 packages or [run the catalogue](guide/source-catalogue.md) from a checkout. For previous applications, see [upgrading from preview.24](preview25-release-notes.md). The [December comparison](tcp-comparison-20261227.md) predates these changes.

## Set up an application

1. Use the .NET 10 SDK and C# 14. Install [matching preview.25 packages](engine-modules.md#what-to-install). The main package includes filter diagnostics and generated setters. For a source build, reference [Idb.Libraries.csproj](../Idb.Libraries/Idb.Libraries.csproj) from the same checkout as the other modules and [include the analyzer](indexed-filters.md#ide-build-and-runtime).
2. Use `InterfaceDB.Contracts` for interfaces, attributes and envelopes. Import `InterfaceDB.Repositories` for repository operations and registration, and `InterfaceDB.Engine.Indexes` for text search, vector providers and match evidence. [Namespace map](namespace-hierarchy.md)
3. Register a store, resolve its `IRepository<T>` from DI, then await `InitializeAsync()`. Give separate databases separate registration keys. Start with [the runnable catalogue](guide/source-catalogue.md) to try the features together.

## Pick the write operation

| What you need | Operation | What completion tells you |
| --- | --- | --- |
| Insert or explicitly submit one object | `await repository.SaveAsync(person)` | Returns the accepted object and revision. With the default conflict policy a stale write throws. |
| Check for edits in a form | `person.IsChanged` | Local state only. The default tracker flags generated scalar assignments immediately. |
| Submit only a pending edit | `await person.PersistChangesAsync()` | Inspect `Exception`, `WasStored` and `WasSkipped`, then keep `Entity` on success. Clean drafts avoid a repository call. |
| Discard an edit | `person = await person.RejectChangesAsync()` | The Boolean tracker reads through the originating repository. Other trackers can undo locally. Pass `reloadFromStore: true` to require a read. |
| Write a collection | `await repository.SaveManyAsync(changes)` | Returns accepted objects in input order. Check provider batch limits and atomicity. Filter a materialized list by `IsChanged` first to omit clean drafts. |
| Hand off independent writes | `IRepositoryWriteQueue<T>` | Admission accepts work into a bounded in-process queue. Await each completion and drain before shutdown. |

**Two checks serve different purposes.** The local tracker can avoid serialization and TCP entirely. The repository can still skip an identical encoded update **after** checking the expected revision. `SkipUnchangedSaves = false` requests explicit writes through `SaveAsync`. A clean `PersistChangesAsync` still returns locally. Keep using the accepted object, since a repository can return a different instance.

[Configure tracking and undo](unchanged-saves.md#choosing-a-strategy) · [Conflicts and revisions](envelope-revisions.md) · [Bounded queue](repository-write-queue.md) · [Retained editing sessions](retained-editing.md)

## Choose a search

| Question | Use | Important detail |
| --- | --- | --- |
| Do I know the saved physical IDs? | [`IRecordBatchReader<T>`](record-batches-and-tcp-tracing.md) | Up to 1,024 input slots. Missing slots are null and repeated IDs retain their positions. |
| Which records satisfy an indexed predicate? | [`QueryManyAsync` or `SearchManyAsync`](indexed-filters.md) | Every referenced member needs a declared index. The planner can still inspect candidates or scan to preserve the expression. |
| Do the characters occur anywhere? | [`Contains`](indexes.md#choose-modes-per-property) | Literal ordinal substring, including inside a word. |
| Does the document contain these words? | [`FullText`](storage-text-search.md#words-and-filters) | Normalized words, all or any, and trailing prefix wildcards. No model is needed. |
| Which eligible descriptions are closest? | [`Vector`](storage-text-search.md#register-an-embedding-model) | Supply an embedding model. Cosine favours higher scores and Euclidean favours shorter distances. |
| Can I show Next, Previous and page numbers? | [`QueryPageAsync`](query-pages.md) | Read `NextToken` or `PreviousToken`. Start with `pageNumber: 1` for numbered navigation. |
| Can I change how a page is selected? | [`ConfigurePagination` and per-query overrides](pagination-strategies.md) | Choose index strategies and a separate combined page. Compare [measured costs](pagination-measurements.md). |
| Can I replace nearest-neighbour selection? | [`IVectorIndexFactory`](query-providers.md#replace-nearest-neighbour-selection) | Register the algorithm separately from the embedding model and the optional combined ranker. |
| Which searches matched each record? | [`SearchIndexesAsync`](storage-text-search.md#query-once) | Share one required filter. Match exact values, words and vectors independently. Deduplicate records and retain clause evidence. |
| Can I reuse the results in different controls? | [`ToGroupsAsync`, `ToSingleCollection` and `ToDictionary`](storage-text-search.md#return-just-the-entities) | Materialize once and change included or excluded modes locally. A product can survive through a second allowed match. |
| Do I have an unindexed business rule? | [LINQ on the returned rows](indexed-filters.md) | Apply the rule before taking the first qualifying row. Over TCP all candidates for this local check must reach the client. |

Use `&&` for the conditions that must hold together in a shared filter. Use `filter` on `QueryPageAsync` or `Where` on `MultiIndexQuery<T>`. Selecting the nearest ten after excluding an expensive category is different from selecting the nearest ten globally and dropping the expensive products afterwards. Only the former can fill all ten eligible places.

## Storage and delivery

* [Memory](memory-repository.md) can run on its own, write through or deliver changes to backing stores in the background. [File](getting-started.md), [SegmentCore](segment-core-storage-provider.md) and [Atlas](atlas-storage-provider.md) have distinct layouts and commit policies. Choose a provider using [storage and caching](guide/storage.md).
* The source also contains experimental [Titan and Orion adapters](../src/InterfaceDB.Storage.Blocks/README.md#registration). Titan uses a single implementation. Remove the old edition selection and keep the existing block size, storage path and keys. [Earlier measurements](titan-community.md) retain their historical labels.
* [Indexed scalar capture](scalar-envelope-processing.md) lets compatible serializers share values between serialization and index updates. [String compression and lazy access](storage-text-search.md#compression-and-lazy-access) can keep a large field unopened during a title read. Eligibility depends on the model, serializer and operation. An index rebuild or a consumer getter can still open a field.
* [Protected fields](storage-text-search.md#search-protected-fields-deliberately) require separate choices for indexing and caching plaintext. Review what a derived index reveals, whether a model can handle the input, and how the restart catalog is protected.
* [TCP](tcp-repository.md) and [local-first or remote-first composition](local-remote-repositories.md) preserve their normal access checks. A write accepted locally can still await synchronization. Some queries need a bounded authorized view on the client. [Check where a search runs](storage-text-search.md#where-a-search-runs) before estimating traffic from the number of results.

## Upgrade an existing project

| Change | Action |
| --- | --- |
| `Idb.*` namespaces in older snippets | Use the [current namespace hierarchy](namespace-hierarchy.md). Rebuild clients, serializers, adapters and host against compatible assemblies. |
| A `Func<T, bool>` passed into the repository | Supply an expression over indexed properties. Move arbitrary callbacks to the returned stream. [Filter diagnostics](indexed-filters.md#upgrading-callers-and-providers) |
| New storage attributes, field codecs or type changes | Review the contract version, migration and compatible readers before opening existing data. Test a restore first. [Changing a stored field](storage-text-search.md#existing-stores) |
| Adding indexes to an existing field | Review the catalog rebuild and any deployed manifest changes. [Index lifecycle](indexes.md#change-an-index-on-an-existing-store) |
| Custom MessagePack formatters | Rebuild for the MessagePack 4 dependency used by this source tree. Verify actual old records and [serializer compatibility](serializer-configuration.md) before rollout. |
| Using `Offset` and `Limit` on `MultiIndexQuery<T>` | These continue to work. To reuse ranked results between reads, [switch to continuations](query-pages.md#show-groups-on-the-same-page) and store the returned token. |
| A previous Titan edition setting | Follow the [Titan migration instructions](../src/InterfaceDB.Storage.Blocks/README.md#titan). |
| Distribution or an application UI | Review the [license and attribution guide](licensing.md) and [file notices](../NOTICE.md) for the source you use. Earlier releases keep their original terms. |

[Feature guide](features.md) · [Interface DB Designer](studio.md) · [Diagnostics](telemetry.md) · [Release history](preview-history.md)
