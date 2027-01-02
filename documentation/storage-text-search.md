<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Search a story without opening its body

This guide describes the source build after preview.24. Use the same build and contract on every reader and writer of a dataset. For a working example with both serializers, see the [hybrid search tests](../tests/InterfaceDB.Serialization.Protobuf.Tests/HybridSearchTests.cs).

[Run a catalogue with no external model](guide/source-catalogue.md) · [Choose a search](current-source.md#choose-a-search) · [Group and filter hits](#return-just-the-entities) · [Protect a field](#search-protected-fields-deliberately)

## Choose the fields

A catalogue screen can show titles while each story stays compressed. Declare only the operations the application actually needs. The following contract supports three different searches on the story and a separate category filter.

```csharp
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;

[StorageScope(VersionTag = "1.0.0")]
public interface IStory : IStoredContract<IStory>
{
    [SearchIndex]
    string Title { get; set; }

    [SearchIndex(SearchIndexMode.Exact)]
    string Category { get; set; }

    [CompressedStorageField]
    [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.FullText | SearchIndexMode.Vector)]
    string Body { get; set; }

    [CompressedStorageField, EncryptedStorageField]
    string? PrivateNotes { get; set; }
}
```

Implement the properties and the usual `Envelope` property on an enrolled class. Register a contextual encryptor for the example because it includes private notes. Omit `PrivateNotes` if the application has no such requirement.

| Use case | Mode | What the index keeps |
| --- | --- | --- |
| Compare the entire string | `Exact` | Original scalar value and physical keys |
| Find a literal fragment, including part of a word | `Contains` | Scalar index with ordinal substring semantics |
| Find words anywhere in a story | `FullText` | Distinct normalized terms and their postings |
| Find similar text | `Vector` | Coordinates from the configured model |
| Perform several of these on the same string | Bitwise combination | The data required by each selected mode |

The ordinary string default remains exact and prefix. `SearchIndexMode.All` still means the five scalar modes (31). Full text (32) and vectors (64) must be selected explicitly. Omit the scalar modes on a long body if you want to avoid keeping the entire text in the resident index. A word list or vector can still be sensitive and can exceed the size of a short document.

## Register an embedding model

A model creates coordinates. A [vector index](query-providers.md#replace-nearest-neighbour-selection) searches those coordinates. An optional [ranker](query-providers.md#ranking-and-order) orders the combined matches. Replace each independently.

The application supplies a thread-safe `ITextEmbeddingProvider`. Register the instance on the same database key before resolving the repository. An unkeyed registration supplies the fallback. TCP clients can set `Embeddings`, `EmbeddingResolver` and `Ranker` on their repository options.

```csharp
using Microsoft.Extensions.DependencyInjection;

services.AddKeyedSingleton<ITextEmbeddingProvider>(configuration.EnvelopeDICacheKey, localModel);
```

The provider returns an `EmbeddingModel` and implements `Embed(string, CancellationToken)`. Use a stable model name, weights or preprocessing version, dimension (1–65,536) and metric. Change the version whenever the coordinates would change. A registered `ITextEmbeddingResolver` can select a different provider per contract and property. When a resolver is present its null result disables that vector branch. A missing provider leaves scalar and full-text queries available. Asking for a vector without a provider fails.

InterfaceDB supplies no external model. A provider handling an explicitly indexed encrypted property must affirm `SupportsProtectedInput` and keep the input local. Choose the provider with the same care as any application code with access to plaintext. An invented vector fixture verifies selection and order only. Validate language, relevance and recall using your actual model and a labelled corpus.

Cosine is the default. It normalizes nonzero vectors and returns larger scores first. Euclidean distance retains the original coordinates and returns smaller distances first. Coordinates must be finite and match the declared dimensions. Null and whitespace-only values have no embedding. Selection computes exact distances over eligible vectors and keeps the best requested candidates. Changing the model requires reopening and rebuilding incompatible index data.

## Query once

For Next, Previous or numbered navigation, follow [Page a query](query-pages.md) and the [strategy guide](pagination-strategies.md). It uses `p.Description.SimilarTo(...)` and `p.Description.FullText(...)` in ordinary repository expressions and can reuse a completed ranking. The builder below returns a bounded stream of match wrappers for one execution.

```csharp
static async Task<MultiIndexGroups<IStory>> FindStoriesAsync(
    IRepository<IStory> stories, string original, CancellationToken token)
{
    var request = new MultiIndexQuery<IStory> { Limit = 25, MaximumCandidates = 10_000 }
        .Where(s => s.Category == "published")
        .Exact(s => s.Body, original)
        .FullText(s => s.Body, "forest rabbit")
        .Vector(s => s.Body, "a bunny in the woods", nearest: 8);

    var results = stories.SearchIndexesAsync(request, token);
    return await results.ToGroupsAsync(token);
}
```

`Where` is mandatory for every branch when supplied. A strong semantic match cannot bring an excluded story into the top eight. Put all shared conditions in one indexed predicate. `Exact` is a result source. Omit it to skip that branch. `FullText` alone never calls a model to encode a query.

The result implements `IAsyncMultiIndexEnumerable<IStory>`. Check `RequestedIndexes` and `Plan` without logging the query values. To process one stream, use `await foreach` instead of `ToGroupsAsync`. Enumerating the stream again runs a new operation.

* A physical record appears once. Its `Matches` list includes each matching clause's zero-based number, property and mode. Vector evidence includes metric, native score and one-based nearest rank. Different physical implementations of a logical key remain separate.
* `Combined` is the selected page. `Exact`, `FullText` and `Vector` are views of that page and reference the same result and entity instances. A record can be in several views. With one vector clause, the vector view is nearest-first.
* By default the union follows clause order. Exact and word hits use ordinal physical key order. Distance ties use that same key order. Aggregate `Rank` and `Score` are null.
* An optional keyed or global `IMultiIndexRanker` receives one authorized set of match lists per execution before pagination. Return one finite score per candidate in the same order. Higher scores come first, ties use the physical key, and ranks start at one. The ranker cannot add a candidate.
* Each request allows up to 16 clauses and 1–4,096 nearest neighbours per vector clause. The default page size is 100, maximum 10,000. `Offset` starts at zero. `Offset + Limit` and each nearest count must fit within `MaximumCandidates` (default 10,000, maximum 1,000,000).
* The candidate bound limits work before final filtering and pagination. Broad postings, prefix expansion, a vector scan or an authorized snapshot can exceed it even when the final page would be small. Narrow the request or deliberately raise the budget. A rejected branch never silently becomes a partial result.
* Each enumeration prepares a bounded page before emitting the first row. A concurrent change that invalidates the committed view can reject that page. Retry the query against a new view. Each offset request runs selection again. [Continuation pages](query-pages.md#choose-what-happens-when-data-changes) can reuse the original selection and check revisions on resume.

### Return just the entities

For a single collection, choose one of the following terminal operations on the result stream. Each consumes it once. It keeps the returned entity references and avoids building three groups. Using a terminal operation again on the stream runs another query.

```csharp
// Include matches from either of these two searches.
var storiesByText = await results.ToSingleCollectionAsync(
    include: SearchIndexMode.Exact | SearchIndexMode.FullText, cancellationToken: token);

// Alternatively, index the same selection by physical record key.
var byRecord = await results.ToDictionaryAsync(
    exclude: SearchIndexMode.Vector, cancellationToken: token);
```

If a reader will change the selection repeatedly, materialize the groups once. These synchronous conversions run on that same page. The grouping pass records the matching index types once per row. Changing the selection reuses that information without walking the match details again.

```csharp
var page = await results.ToGroupsAsync(token);
var byText = page.ToSingleCollection(exclude: SearchIndexMode.Vector);
var byKey = page.ToDictionary(include: SearchIndexMode.FullText | SearchIndexMode.Vector);

// Only use a custom key when it is unique within the selection.
var byTitle = page.ToDictionary(s => s.Title, StringComparer.OrdinalIgnoreCase,
    include: SearchIndexMode.Exact);
```

The filter runs on the **returned page**. The list preserves combined order. An entity remains once if any permitted match survives. For example, excluding vector retains an entity that matched both a word and a vector. A vector-only match drops out. Existing evidence stays intact. No replacement rows are fetched and no ranking runs again.

* Use `Exact`, `FullText` and `Vector` with bitwise OR. Omitting `include` accepts all three. An explicit zero includes none. Exclusions take precedence. `SearchIndexMode.All` is the legacy scalar mask and is invalid as a result filter.
* The default dictionary uses ordinal physical keys. Both dictionary helpers also accept an entity key selector and an optional comparer. Null or duplicate keys fail. Reading a lazy field in a selector can open it. The selector runs only for retained entities.
* Omitting a branch from the original request avoids that work entirely. Excluding it from the response changes only what the application sees. Required indexed predicates and access checks still apply before selection.

### Implement a repository provider

An implementation of `IMultiIndexSource<T>` can use `var clauses = query.GetClauses(out var requiredFilter);` to validate the request and inspect its read-only clauses. Apply the required filter to every authorized branch before selecting neighbours or calculating counts. If a branch cannot run, fail the operation explicitly. Use `query.AsStream(plan, rows)` for the bounded, deduplicated page. Keep the filter, captured values and `IndexClause.Value` out of plans and diagnostics.

### Words and filters

Full text uses Unicode NFC and invariant uppercase. Letters and digits form words, and combining marks can continue one. Punctuation separates words. Repeated terms count once. The default `WordMatch.All` intersects word postings, starting with the smallest. Use `WordMatch.Any` to take their union. A final `*` on a word expands matching terms using the registered prefix index. A clause admits up to 16,384 UTF-16 code units and 64 distinct search terms.

| Text | `forest rabbit` | `forest rab*` |
| --- | --- | --- |
| rabbit in the forest | yes | yes |
| forest | no | no |
| rabbitry forest | no | yes |

There is no phrase, stemming or fuzzy syntax. Keep using [scalar filters](indexed-filters.md) for ordinal strings, comparisons and ranges. A vector-only or word-only property cannot supply a scalar predicate. `IDB006` and `IDB007` cover undeclared and opaque filters. `IDB009` rejects a direct selector that lacks the requested mode. Runtime validation still applies when the compiler cannot see the expression. Filter the returned stream or grouped page in application code for any additional unindexed criteria. Client-side filtering cannot refill an already limited page.

## Compression and lazy access

Mark a readable, writable string on a storage interface with `[CompressedStorageField]`. No change to the C# string type is needed. Null, empty and whitespace values remain distinct. The field codec encodes the accepted string once. InterfaceDB uses GZip when the encoded string reaches 256 bytes and the result is smaller than the raw field. Both representations have the same 14-byte frame overhead. The field table and envelope also occupy space. Small or incompressible strings can increase total size.

Use `StoragePolicy.StringCompression` to set `MinimumBytes`, `MaximumExpandedBytes` (default 16 MiB, including the field codec's encoding) and an optional `IStorageCompressor`. An explicit compressor takes precedence over keyed and global DI registrations. Codec 0 means raw, 1 means GZip. Assign a permanent, distinct byte ID to an application codec. It must fill the exact bounded output or fail. Keep the old codec available to migrate an existing database. A missing codec, bad frame or invalid expansion fails when the field must be opened.

1. On save, prepare the allowed index data from the logical string. If conflict resolution produces a replacement, use that value. Encode the field, compress when beneficial and then encrypt a protected field. Publish the new view only after a successful commit.
2. An interface read keeps the encoded representation with that record revision. Opening a title can leave the body untouched. Accessing a protected body authenticates and decrypts it before expansion. Ordinary decoded strings are cached on that returned instance. Protected strings are decrypted again on repeat access unless their declaration explicitly sets `CacheDecryptedString = true`.
3. An eligible title edit can reuse the unchanged body, postings and vector. A key, schema, context or revision change can require additional work. A setter replaces the field, including an assignment of null. [Skipping an unchanged save](unchanged-saves.md) is a separate check enabled by default for eligible writes. A changed record can still require a complete envelope write.

The built-in field encryptors give InterfaceDB exclusive ownership of each new ciphertext buffer. This lets an unchanged save reuse those bytes until a caller asks for writable access. A custom provider can implement `IFieldCiphertextReuse` to check key validity. Only set `TransfersCiphertextOwnership` to true if every encryption returns a fresh buffer that the provider will never reuse or modify. Otherwise InterfaceDB takes a private snapshot.

Whole-envelope encryption still opens the outer record. Reading a concrete object, mapping a projection, synchronizing records, rebuilding an index and evaluating a residual scalar predicate can open fields. First access is not a promise that no other authorized path will need plaintext.

### Existing stores

Compression is an opt-in storage schema change. The IDB6 header, Protobuf v1 envelope and TCP framing remain unchanged. Encoded fields use reserved entries in the existing field table. A frame records its version, codec, expanded length, data and truncated checksum. The checksum detects accidental damage. Only authenticated encryption protects against deliberate modification.

* Give an existing contract a new schema version and an explicit migration when adding or removing compression. Back up and test on a copy. Keep older readers and writers away from the new field representation. A migration reading a plain compressed field must declare it on the registered migration shape. Test key and codec changes against the source.
* The built-in serializers carry the full field table. A custom serializer needs `IStorageFieldTableSerializer` and must preserve its contents using `Export` before writing and `Import` when reading. A decorator must propagate the capability honestly. The public ciphertext dictionary alone does not include the private plain frames.
* Review mixed attacker-controlled and secret content before compressing a protected string. Encryption still exposes lengths. An application that logs returned strings or captures memory can expose plaintext.

## Search protected fields deliberately

```csharp
[CompressedStorageField]
[EncryptedStorageField(AllowSearchIndex = true)]
[SearchIndex(SearchIndexMode.FullText)]
string? InternalNotes { get; set; }
```

A type-wide index skips encrypted properties. Opt in on the property itself and specify the desired index. An explicit index without consent fails configuration. The `IDB008` warning calls out exposure in authorized memory. Suppressing the warning changes no runtime check. A protected field cannot double as a storage access claim.

Authorized memory can contain values, keys, terms and vectors, even with getter caching disabled. Guard process dumps, diagnostic snapshots and provider logs. An index grants no read permission. Embedded repositories own their keys. An opaque TCP client retains its keys and derives its indexes locally. A trusted projection requires the host to authorize that view. A query cannot elevate that authority.

Eligible SegmentCore and Atlas repositories with a protected index can save an authenticated, encrypted copy of the **whole mixed catalog** using the record encryption binding. The provider, repository, contract, version and index schema identify that copy. Temporary replacements are encrypted before writing. No plaintext fallback is permitted. Protected repositories without that opt-in continue to discard plaintext catalogs.

On startup the repository checks identity, schema, integrity and freshness before publishing a restored view. A valid checkpoint can avoid opening every source body. Missing, damaged or stale derived data can be rebuilt from authorized records. An unreadable source, key-provider failure or storage error must be resolved. Keep source records and keys when discarding a derived index. A derived copy is never a backup.

A protected checkpoint has a 128 MiB budget. Individual serialized index values are limited to 16 MiB. When a marked field also needs its complete scalar, its checkpoint copy can use an independent GZip representation if smaller. Expansion of those compressed catalog strings has a cumulative 128 MiB budget per load. Test the limits on your corpus. Ordinary plaintext catalogs require a trusted volume. See [local search indexes](local-search-indexes.md) for write-behind policy and the separate TCP host checkpoint settings.

## Where a search runs

| Path | Behaviour |
| --- | --- |
| Embedded File, Memory, SegmentCore and Atlas | Select from the current isolated resident view, then read the bounded physical hits. File rebuilds in memory. Memory has no durable restart. SegmentCore and Atlas can restore eligible local catalogs. |
| Search-enabled TCP | A trusted host can narrow the authorized snapshot using a safe part of the required `.Where(...)` filter. The client rechecks the full filter before nearest-neighbour selection. Branch values, embeddings and ranking stay on the client. |
| Plain TCP with stable change tracking | The client can retain an eligible index, refresh it from the authorized feed and fetch the selected records in batches. Initial build or loss of continuity can require a full authorized view. |
| Opaque encrypted TCP | The host receives no search literals, model values or client field keys. The client searches a bounded authorized snapshot and may need every visible record, even for a one-hit query. |
| Trusted TCP record view | The host controls the returned records. A projection must implement `ITcpSearchFields` and allow every referenced field. Only approved scalar filters can run on the host. The client searches the approved view. |
| Local-first and remote-first repositories | Reconcile through the existing synchronization policy. Exclude pending deletions and enforce cache approval. Use a current isolated local index where possible, otherwise evaluate a bounded reconciled snapshot. |

For a direct, unpaged search, an eligible retained client index takes priority. Otherwise a selective required filter can reduce transfers and document embeddings. A broad filter can still fetch the whole authorized view and adds host work. Each returned object is shared across its result groups.

### Temporary indexes after host filtering

For a direct, unpaged search on plain TCP, this optimization runs automatically when the host successfully applies a required scalar filter and the client builds a one-use snapshot. Retained indexes, pages, record projections and full-snapshot fallbacks keep their existing paths.

The client keeps scalar values to recheck the complete filter before ranking. It can skip building temporary lookup tables for ordinary scalar fields used only by that filter. An exact result clause still needs its own lookup. For a full-text query, the client keeps postings for the requested words across all clauses on the same field. A prefix such as `fore*` anywhere on that field requires its complete vocabulary so expansion limits still apply.

Host filtering can reduce the rows sent. Trimming temporary indexes saves work **after** transfer. A broad query can receive every visible row even with a small final result limit. See the [TCP measurements](performance-results.md#planner-journal-and-tcp-search) for examples.

The host sees any scalar values it evaluates. Set `UseServerSearch = false` to keep all search arguments on the device. A host query policy applies only to expressions evaluated there. Use a restricted record view to keep protected values off the client. See [TCP search and execution limits](tcp-repository.md#server-side-search).
