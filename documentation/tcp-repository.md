<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Online TCP repository

> **Preview.24.** See [the upgrade requirements](current-runtime.md) before using this guide with existing databases.

The optional `InterfaceDB.Transport` package supplies `TcpRepository<TContract>`
through `IRepository<TContract>`. Use matching client and host builds. The committed
read capability below is in the source tree and requires both ends to be rebuilt. Review [connection recovery](tcp-connection-reliability.md)
and [data policies and DI registration](data-access-policies.md).

```text
Application -> TcpRepository<T> -> TLS TCP -> one server database -> persistent server files
            <- disposable pub/sub refresh hints <- server
```

The client has no persistent local database and no offline write queue. It can retain bounded
key metadata in memory for one signed-in account. An optional search index also retains
indexed scalar values in memory. A disconnected read or write fails.
The host runs the storage engine and owns its files.
The original protocol carries opaque envelopes. A versioned host deploys trusted validation and
migration code with the server. For devices that should see only selected properties, use
[TCP record access](tcp-record-access.md). Both ends must opt in. This keeps storage metadata,
encryption keys and write decisions on the trusted host while preserving the typed API.
Protected record protocol v2 also binds each update and delete to a server-issued
[identity proof](tcp-record-access.md#what-protects-a-save). Upgrade the client and host together.

## Application query pages in the current source

Use [`QueryPageAsync`](query-pages.md) for a typed continuation across ordinary connection renewals on the same repository. The application token has its own scope and lifetime. Keep transport `AfterKey` values, synchronization cursors and lease handles inside the transport.

A trusted host can narrow eligible records for a translatable indexed condition. Text and vector selection stay on the authorized client. Opaque and projected reads can require a bounded snapshot. One application page can span many frames. Inspect [execution location, materialization and frame bytes](query-providers.md#read-the-diagnostics) before assuming that a small page implies a small transfer.

## Supported behavior

Use `AuthenticationMode.Provider` with an
`IClientCredentialsProvider` for [native database accounts](native-account-authentication.md).
Use matching client and host builds. Password verification happens for each storage lease
by default. Both sides can [opt in to one login per TLS connection](native-account-authentication.md#optional-login-per-tls-connection).
Multi-account hosts require an explicit partitioning policy. Account/scope binding, committed
copies, revisions and notification semantics remain unchanged.

In JWT mode each storage API call supplies the signed-in user's current JWT over TLS. The server validates signature, exact
issuer, audience, expiry and configured permissions. The server's access policy resolves a private-user,
group/account or unrestricted dataset. Client selectors require authorization; the server returns an
opaque scope identity which the client binds to its repository and cache.

Under the host's data-scope lease, the client reads the authorized data needed
for the operation and releases the lease. Enumerations buffer results before yielding to
application code. A second client sees completed changes on its next call.

### What the two repositories share

The local and TCP adapters both use `InterfaceRepositoryDb<TContract>` for typed
operations. They share the envelope lifecycle, serializer contracts and revision
checks. A local registration binds that code to a local provider. The TCP adapter
binds it to a signed-in session and handles network deadlines, disconnections,
change cursors and subscriptions. A [local/remote repository](local-remote-repositories.md)
can compose the two and choose which one to read or write first.

One typed operation can need several messages. For example, a lookup may fetch the
revision clock and a record separately. A search may need several pages. All those
reads must agree on one committed state, even when another client saves or deletes a row.

With matching builds, typed reads over a SegmentCore, Atlas, Orion (OrderedTree)
or Titan journal automatically use a
[committed read view](tcp-transport.md#committed-read-views). This includes a
versioned SegmentCore host. There is no new configuration setting.

Suppose record B has revision 1 and a writer is flushing revision 2 to disk.
An independent reader gets revision 1 without waiting for the flush. A search
that already started keeps revision 1 for all its pages. A new operation after
publication sees revision 2. The same rule covers inserts and deletes. Saving
a stale copy still goes through the normal conflict checks.

One `TcpRepository<TContract>` instance still runs one operation at a time on its
private connection. Concurrency here is **between independent sessions**. The host
coordinates the mutable search index for each authorized scope until it has
selected the candidates. Other sessions can read result pages and commit writes
while a client retrieves its selection. Stores without this capability use the
existing coordinated lease. Keep the same authorization and durability settings.

### When a remote save succeeds

By default a successful journaled save includes the server's durability barrier.
Awaiting `SaveAsync` frees the caller's thread while it waits for the reply.
Changing the server's physical I/O path alone leaves that contract intact.

**An early success can be lost.** Enable it only when the application can
reconstruct the latest data. Use separate aliases for applications with
different requirements. The following example assumes an existing authenticated
host configuration and client options. Register `serverStore` on the host, keep
the existing identity checks, and allow the same acknowledgement mode in the
access policy. Here `AllAfterWrite` is appropriate only for an application
already entitled to all operations.

```csharp
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Security.Authorization;

// Server
await using var serverStore = await SegmentCoreEncodedEnvelopeStore.OpenWithWriteOptionsAsync(
    path, new(StorageWritePath.PreferDirect, WriteAcknowledgement.AfterWrite));
var accountPolicy = new SubjectDataAccessPolicy(EncodedStoreCapabilities.AllAfterWrite);

// Client
var options = existingOptions with
{
    RequiredCapabilities = EncodedStoreCapabilities.AllAfterWrite
};
await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(options);
await client.PutAsync(key, encodedBytes);
await client.FlushCommitsAsync();
```

For a restricted grant, retain its operation bits and replace only `DurableCommits`
with `AfterWriteCommits`. Host registration, access policy, discovery and client
must agree. A request with both flags or neither flag fails. The default `All`
value keeps the original durable contract. Earlier builds cannot silently opt in.

`FlushCommitsAsync` uses the existing checkpoint operation and requires that grant.
It can perform additional maintenance. It covers earlier completed writes on the
**same live session**. A replacement connection cannot prove that previous writes
survived a restart. On failure the result is uncertain. Reconcile the affected
records and refresh any dependent caches before continuing.

A typed `TcpRepository` reports `CommitDurability` as `Performance` for early
acknowledgements. Its operations can use different leases, so it exposes no
later group confirmation. Choose the durable default for per-save confirmation,
record synchronization, key migration, protected rollback state and managed
datasets. The [storage guide](configuration.md#choosing-when-a-save-returns)
also covers embedded repositories.

### Choosing a read

| Need | API | Data transferred |
| --- | --- | --- |
| One exact physical record, even on a new client | `ITcpRecordReader<TContract>.GetByRecordIdAsync(id)` | One record if present. Opaque mode also reads the clock. |
| Several exact physical IDs | [`IRecordBatchReader<TContract>.GetByRecordIdsAsync(ids)`](record-batches-and-tcp-tracing.md) | Requested records under one lease, in bounded windows where supported. |
| First or all members of a logical key | `QueryFirstByStorageKeyAsync` or `QueryManyByStorageKeyAsync` | An initial bounded snapshot, then changes and requested records. |
| Additional application predicate | `.Where(...)` on the returned stream | Runs in the consumer. The repository only receives the initial filter. |
| Indexed expression | `Query*` or `Search*` with a predicate | A [search-enabled host](#server-side-search) returns the matches. Other calls use the original snapshot or client tracking. |
| Catch up a local replica | `ReadDeltaAsync` | Changes since a cursor, with a snapshot on first use or expired history. |

Use the physical ID returned by a read or save. Do not manufacture it by parsing a suffix.
For example, the logical key `order-6` can have a physical member `order-6-0`.
An exact lookup of `order-6` returns null when only `order-6-0` exists.

```csharp
var reader = services.GetRequiredKeyedService<ITcpRecordReader<IMyContract>>("remote");
var record = await reader.GetByRecordIdAsync(saved.Envelope!.EnvelopeCacheKey, cancellationToken);
```

Every direct read opens an authenticated session, binds the account and authorized scope,
and checks the record's revision and byte limit. A record ID grants no permission.
This operation checks the requested reply alone. It neither inspects unrelated records
nor certifies that the complete collection will fit in a later query.

### Server-side search

For a retained plain-envelope index, set `TcpSearchOptions.RetainUnchangedIndexEntries`
to keep unchanged scalar keys in their existing posting lists during incremental
refresh. The default removes and reinserts the row. Opt in only when the order of
tied matches does not matter. The first tied hit and page boundaries can differ.
This setting leaves projected record views, full rebuilds and deletions alone.

In the current source build, use `Query*` or `Search*` with an expression on the storage **interface**.
[All row members in this predicate need indexes](indexed-filters.md). A subsequent LINQ operation on
the returned async stream runs on the client. The TCP repository does not expose an `IQueryable` provider.

For example, a name field with the following declaration supports exact, prefix, suffix and
substring indexes. Keep the deployed interface and the manifest's index definition in sync.

```csharp
[SearchIndex(SearchIndexMode.Exact | SearchIndexMode.Prefix |
             SearchIndexMode.Suffix | SearchIndexMode.Contains)]
string Name { get; set; }
```

**Enable search on the host for each alias that needs it.** An opaque byte store cannot infer
the application's property mappings. Choose the registration that fits the existing store.

```csharp
// An existing plain repository. Use the deployed contract and the same enrolled serializer.
var registration = new TcpStoreRegistration("players", manifest, store)
    .WithServerSearch(contract, serializer, new TcpSearchOptions
    {
        MaximumRecords = 10_000,
        MaximumBytes = 64L * 1024 * 1024,
        MaximumCachedPartitions = 4
    });
var options = hostOptions with { Stores = [registration] };
```

Here `contract` is the application's `IDbContractConfigDto<IPlayer>`. Supply the
`IRevisionObjectSerializer<IPlayer>` from the trusted host's composition root. For plain
MessagePack use the default decoder with an explicit implementation allowlist, for example
`new BinaryObjectSerializer<IPlayer>(runtimeTypeAllowlist: new(typeof(Player)))`.
A trusted host must be able to read every stored implementation. For Protobuf, both ends
must use the same frozen mapping. Set `SupportsRetainedIndexValues = true` when constructing
both serializers only if callbacks and indexed getters are deterministic. A custom plain
decoder can opt in through `IStableIndexValueDecoder` under the same conditions. Never opt in
for transformations that depend on the caller or unreported state.

```csharp
// A host-owned record endpoint. Continue to use the approved view and write policy.
var registration = new TcpStoreRegistration("players", manifest, store)
    .WithRecordAccess(contract, serializer, fields, writePolicy)
    .WithServerSearch();
```

Use `TcpRecordFields<IPlayer>` for `fields`. Server search can use only the readable properties
of that view that also have a declared index. The application filter runs on the client for
any remaining terms that cannot be evaluated by the server.

**What an index declaration does.** `[SearchIndex]` chooses the searchable values and
operations. A local repository maintains those indexes as records change. Plain TCP
server search reuses the authorized partition's indexes by default when change tracking
is available. A TCP record view can run additional application code to turn a stored
row into the values the caller sees. A stored value alone cannot tell the host whether
that transformation is identical for all readers. The host therefore chooses the
lifetime of the projected index separately.

**For a stable plain record view**, enable reuse once on the host alias. No client
configuration or protocol change is required.

```csharp
var registration = new TcpStoreRegistration("players", manifest, store)
    .WithRecordAccess(contract, serializer, fields, writePolicy)
    .WithServerSearch(new TcpSearchOptions
    {
        ReuseStableProjectedIndexes = true,
        MaximumCachedPartitions = 4
    });
```

Only enable this when all the following conditions hold.

- Every change is reported through the store's scoped change feed. Writers must use the
  same authoritative path. A provider that accepts untracked writes cannot support reuse.
- All readers of a partition see the same projected values for an unchanged revision.
  This includes the view factory, getters, setters, conversions and serializer. Keep
  temporary indexes if these depend on roles, claims, time or any other untracked state.
- The host can keep **every visible indexed scalar** in memory between operations until
  eviction or host disposal, including after disconnection. It must use a stable plain
  decoder. The default MessagePack decoder qualifies. Protobuf needs a stable mapping as
  described above. Encrypted fields, scoped keys, contextual serializers and key rotation
  reject the option during registration.

Each registered alias has its own search executor bound to its contract and view. The
policy selects a data partition before each search. All approved readers of the same
partition share one index set. For example, two family members share one set, while an
account belonging to two families searches a separate set for each family. A user-only
policy still isolates each user's private dataset. An unrestricted shared dataset uses
one set. Login changes and token refreshes alone do not create indexes.

By default the first search builds all visible indexes in memory. Later searches catch up from
the change feed inside a newly authorized lease. The host reads the current matches,
reuses views already read within that call, checks revisions and signs each returned
record for this caller. Each page still requires permission. The index retains no
entities, results, credentials, proofs or permissions. One reader cannot use another
reader's proof to edit a shared record.

A direct SegmentCore host can refresh a large set of changed keys in bounded batches
under the same lease. It restores change order and checks missing replies individually,
including deletes. Small change sets, projected views and stores that cannot guarantee
current batch reads keep point reads. The server still evaluates the predicate and
checks returned revisions against storage.

Each retained partition consumes one idle slot. Expired history, eviction, host restart
or changed transport limits can force a fresh build. An unsupported feed falls back to
scanning. A missing or stale match fails the request and invalidates the index.
See the [measured tradeoffs](tcp-projected-index-reuse.md).

**To recover retained indexes across host restarts**, configure
[`TcpSearchOptions.LocalIndex` on the server](local-search-indexes.md#tcp-host).
This optional encrypted local checkpoint also works with eligible plain envelope
searches. Each search still needs the current authorization and change feed. Set a
new `DatasetVersion` after restoring or forking a database. Leave this option unset
for memory-only operation.

For a read screen whose first operation is a supported indexed search, you can issue
that search directly. A fresh client can avoid loading the whole partition first.
The server still authenticates the session, checks the scope and catches up its index.
The first search on a restarted host can include index recovery or a rebuild.
Call `InitializeAsync` explicitly when you want the full authorized snapshot validated
at startup. A successful search alone does not establish that every stored object
can be materialized by this client.

**For other record views**, keep the default `.WithServerSearch()` or set
`MaximumCachedPartitions = 0`. The host reads the authorized records and builds temporary
indexes for just the fields and modes the validated query needs. It reuses matching
view bytes within the call. This also supports host-owned storage encryption.
Custom projections and synchronized endpoints keep their existing repository paths.
See the [runnable profile sample](../samples/InterfaceDB.TcpRepository.Client/README.md).

**On the client**, keep the matching application contract, data scope, TLS and authentication.
The following calls use an injected `IRepository<IPlayer>` from `AddTcpRepository`.

```csharp
var exact = await players.SearchFirstAsync(p => p.Name == "Ada Smith", token);
var prefix = players.SearchManyAsync(p => p.Name.StartsWith("Ada", StringComparison.Ordinal), token);
var suffix = players.SearchManyAsync(p => p.Name.EndsWith("Smith", StringComparison.Ordinal), token);
await foreach (var match in players.SearchManyAsync(
    p => p.Score >= 50 && p.Name.Contains("mi", StringComparison.Ordinal), token))
{
    // Each returned object retains its revision for a subsequent save or delete.
}
```

Enumerate `prefix` and `suffix` to execute those queries. No explicit `InitializeAsync` is
needed to search. Calling it independently still requests the initial client snapshot.

| Expression | Host behavior |
| --- | --- |
| `==`, `!=`, static `string.Equals` with ordinal semantics, nullable guards | Compare approved scalar values. Equality can use the exact index. |
| `p.Name.Equals("Ada")` or `p.Name.Equals("Ada", StringComparison.Ordinal)` | Use the exact index if all names in scope are non-null. If any are null, preserve the original client behavior. Prefer `==` for a nullable field. |
| `StartsWith`, `EndsWith`, `Contains` with `StringComparison.Ordinal` | Use the corresponding declared index when the planner selects it. A missing text direction can be evaluated against indexed values on the host. |
| Plain `StartsWith` or `EndsWith`, or explicit `CurrentCulture` | Keep the culture-sensitive comparison. The host evaluates values only if culture and sort version agree. Otherwise the client evaluates the expression. Plain `Contains(string)` is ordinal. |
| Ranges, Boolean flags, `&&`, `\|\|` | Use the existing planner on indexed interface properties and recheck the complete predicate. Safe integral promotions use the same rules as local indexes. |

A default indexed string has exact and prefix indexes. Declare `Suffix` for the reverse
RadixForge index and `Contains` for substring indexing. Adding a search method does not add an
index silently. See [.NET string comparison semantics](https://learn.microsoft.com/en-us/dotnet/standard/base-types/best-practices-strings)
and [sort versions](https://learn.microsoft.com/en-us/dotnet/api/system.globalization.sortversion?view=net-10.0).

**Combining indexed and unindexed properties**

Suppose `Score` is indexed and the readable `Note` property has `[NotSearchIndexed]`.
Send the indexed condition to the repository. Check the note on each returned player.

```csharp
var match = await players.SearchManyAsync(p => p.Score >= 50, token)
    .Where(p => p.Note == "finalist")
    .FirstOrDefaultAsync(token);
```

An eligible host receives the score condition and returns authorized candidates with
permitted fields and revisions. Only the caller checks `Note`. Passing both properties
inside the repository call fails with IDB006 or a runtime argument error. The value
`"finalist"` stays on the client. The stored value of
`Note` must already be readable in the configured view for that comparison to be meaningful.
Omitting a field from a projection keeps it unavailable. Marking a field unindexed alone
does not restrict who may read it.

- With `A && B`, either side can narrow the candidate list. Both eligible sides go to the host.
- For `Score >= 50 || Note == "a"`, filtering by score first would lose matches. Index
  both properties or run the complete condition on the client over a sufficiently broad
  response. With two indexed conditions joined by `||`, both need a safe bound for the
  host to narrow the results.
- When no indexed condition can narrow the result safely, use the normal client search path.
  It may need the whole authorized collection. Use pure predicates and stable captured values.
  Nested compiler-generated captures of scalar locals are supported. Application getters,
  ordinary object fields and method calls are never executed to extract search parameters.
- Index eligibility is per property. The planner can recheck an indexed scalar on the host
  even when the requested comparison has no dedicated index direction.

**Execution and limits**

- `UseServerSearch` defaults to true on the typed client. Both peers must support it and the host
  must opt in for this alias. Set it to false to keep search arguments on the device. Passing a
  filter can reveal the search terms to the trusted host, even if nothing matches.
- In a [multi-index search](storage-text-search.md#where-a-search-runs), only the required
  `.Where(...)` filter is eligible for host evaluation. Exact, full-text and vector branch
  arguments stay local. The client applies the complete filter before top-K and ranking.
  Direct searches prefer a compatible retained client index when enabled. A host policy
  governs only the expressions the host evaluates. Enforce field visibility in the returned
  record view as well, since clients can examine every value they receive.
- For plain storage the first query builds the scoped index under the operation lease. This can
  take longer than a snapshot. Warm queries validate the change cursor and apply insertions, edits
  and deletions. Expired history triggers a rebuild. The cache stores indexed scalar values,
  keys, sizes and revisions in host memory. It holds no payloads, grants or access tokens.
  Keep the indexed view stable within a partition. Set `MaximumCachedPartitions = 0` when the store
  cannot guarantee a complete change feed. The default of four is an idle-partition limit per
  alias. Active requests and index structures also need memory. `MaximumBytes` bounds encoded data,
  not total process memory. Supply an `IPropertyIndexFactory` via `TcpSearchOptions.IndexFactory`
  to select the host's index provider independently of the client's.
- A fully translated `SearchFirstAsync` requests at most one match. A partly translated
  first search fetches the candidate pages before applying the full predicate locally.
  An earlier candidate can fail the local test. `SearchManyAsync` fetches bounded result pages,
  validates revisions and rechecks the predicate before yielding objects. A terminal
  [inline read](#inline-reads-on-an-authenticated-connection) can release its lease
  before client validation finishes. The client still validates the entire reply.
  No ordering is promised between different queries. Avoid mutating captured values during a call.
- Only eligible direct indexed scalar terms, constants and captured scalar locals travel
  in the search request. Nested property paths, arbitrary calls and unsupported conversions
  stay local. Implementation-specific predicates, hosts with search disabled and client-encrypted storage
  keep the existing client evaluation path. If enabled, client index tracking is the next eligible path. Otherwise a bounded authorized
  snapshot may be transferred. A host that cannot plan within its limits can decline before the
  first page. The original client snapshot limits still apply to the entire authorized collection.
- Each page checks the lease, scope, read, enumeration and batch-read permissions, including after
  work completes. Denial, timeout, malformed replies, partial results and stale revisions fail the
  operation. They do not trigger a second query with a different access path. Search does not write
  records, reserve revisions or publish change events.

### Decoding large reads on the client

`TcpRepositoryOptions<TContract>.UseParallelSnapshotDecoding` defaults to false. Set it
to true to let compatible serializers decode large read-only snapshots and search results
on several cores. The client must still have room for the bounded snapshot and all
returned objects. Keep `MaximumSnapshotBytes` and `MaximumSnapshotRecords` in place.
This option changes neither the number of records requested nor the server index.

Only opt in if the model's constructors and envelope setters can run concurrently.
The decoder and the envelope lifecycle must both support parallel reads. Small requests,
projected records, encrypted fields and rotation-aware serializers keep the sequential path. Work is
bounded by `StoragePolicy.MaxReadConcurrency`, available CPUs and the internal read
window. Use 1 for sequential reads. Workers write to distinct result slots. A bad row
or cancellation aborts the snapshot before application code sees any row. Measure
CPU and peak memory on the target device before enabling this for many readers.

Add `UseSnapshotReadAhead = true` to overlap the next page with decoding the current
page. It requires `UseParallelSnapshotDecoding`. The client uses one socket reader and
keeps at most one extra request in flight. It validates counts, bytes, unique keys,
versions and revisions before your filter sees any object. A later page can fail
after earlier constructors have run. Keep model construction free of side effects.
Eligible server searches also use this decoder for a single page of 192 to 1,024
matches. It validates the page and decodes into ordered result slots without first
collecting the records into a second snapshot. There is no next request in this case.
Smaller single pages, ineligible decoders and enumerations with a misplaced clock
keep the ordinary path. Application code only receives a complete, validated result.

On the host, `TcpSearchOptions.MaximumBuildConcurrency` defaults to 1. Try 2 or 4
on a host with CPU headroom. Values from 1 to 8 are allowed. The host can decode
large pages of small plain envelopes in parallel when the decoder permits it.
It still invokes index getters and inserts rows in order. Projections, rotation-aware
decoders and decoders without the parallel capability keep sequential indexing.
This affects building the index. A warm search can reuse an existing index either way.
The contract's normalized read limit also caps the host build. The optional
[read execution strategy](read-execution-policy.md) can reduce the worker count
inside an eligible window. Configure it separately on the host's contract and
on the client's storage policy. It never enables parallelism by itself.

### Repeated indexed searches on the client

For repeated contract searches on a long-lived client, opt in before constructing the
repository or registering it with `AddTcpRepository`. To select client tracking even
on a host with search enabled, turn off server execution as shown here.

```csharp
var tracked = options with { UseServerSearch = false, UseChangeTrackingForSearches = true };
await using var players = new TcpRepository<IPlayer>(tracked);
await players.InitializeAsync(cancellationToken); // Optional. Pays the initial snapshot cost here.
await foreach (var player in players.SearchManyAsync(
    p => p.Score >= minimumScore, cancellationToken))
{
    // Use an ordinary editable record. Only saved edits affect future searches.
}
```

The first search or explicit initialization reads the entire authorized collection.
The client retains its contract's indexed scalar values, physical keys, sizes, revisions
and a change cursor until disposal. It retains no payloads, decoded records or access grants.
Keep tracking disabled if the indexed values should leave memory with each session.

Every call still authenticates and obtains a fresh operation lease. The client checks
the change feed and revision clock, removes deleted keys and indexes current values for
changed records. It runs the query planner locally and fetches the remaining candidate
records with bounded `GetMany` calls. It checks sizes and revisions, then evaluates
the complete predicate on fresh objects. A candidate may fail a residual condition.
The server receives ordinary storage requests, including candidate keys. Neither
the expression nor the index is sent to the server. No protocol change is required.

Use this option only with stable indexed getters and a store that reports every
change or invalidates the cursor whenever history is lost. The visible data must
be stable for the bound account and scope between reported changes. The option
uses a stable plain decoder, metadata-only caching and the
`Read`, `Enumerate` and `GetMany` capabilities. Projected views, encrypted stores,
decoders without the stability capability and implementation-specific searches keep their existing snapshot
path. An unavailable feed, an expired cursor, a large backlog, new negotiated
limits or a scan plan can also require a full snapshot. The snapshot limits cover
the whole collection even for a single match. Denied access, missing expected
candidates and invalid responses fail the read.

### Selecting the index provider through dependency injection

Register an `IPropertyIndexFactory` from `Idb.Core.Abstractions.Indexes` under the
same database key as the repository to choose its index implementation. Without
a matching key, `AddTcpRepository` uses the application's unkeyed factory, which
defaults to `ManagedPropertyIndexFactory`. The contract's `[SearchIndex]` declarations
select the properties and operations. No separate TCP index schema is needed.

Use `IIndexRepositoryFactory` from `Idb.Storage.Abstractions.Memory` under the same key
to choose how the client holds its resident index rows. A host selects these independently
through `TcpSearchOptions.IndexFactory` and `IndexRepositoryFactory`. For examples and
lifetime rules see [choosing an index](indexes.md#replace-one-part-at-a-time-with-di).
A [checkpoint store](local-search-indexes.md#tcp-host) only saves restart data.

```csharp
services.AddKeyedSingleton<IPropertyIndexFactory>("players", playerIndexFactory);
services.AddTcpRepository(options with { UseChangeTrackingForSearches = true }, "players");
services.AddTransient<PlayerSearch>();

// In a consumer's constructor, request the account's keyed repository.
public sealed class PlayerSearch([FromKeyedServices("players")] IRepository<IPlayer> players)
{
    public IAsyncEnumerable<IPlayer> FindAsync(int minimum, CancellationToken token)
        => players.SearchManyAsync(p => p.Score >= minimum, token);
}
```

The factory creates a fresh empty index for each property. The repository owns
these indexes and reuses them across eligible searches, including after another
client saves a change. Resolve the repository from the account's service provider
and let it update the indexes under each new authorized lease. Sharing a populated
index between repositories would mix independent change cursors and could cross
account boundaries. Client DI cannot read an in-memory index in the server process.

### Keyed operations and writes

By default, initialization, a full delta or the first keyed operation can build a directory
of physical IDs, encoded sizes and revisions under the current server cursor. Subsequent
key lookups, existence checks, saves and deletes refresh this metadata under a new
authenticated lease. Only changed keys and required records are fetched. Stable keyed
writes validate the incoming indexed properties without constructing a search index
over the entire collection. The host still checks the current protected record before
accepting a mutation. By default the next refresh includes the client's own commits. This can read
a recently changed record once for refresh and again for host validation.

The directory retains no payloads, objects or authorization grants. It is discarded on
disposal. Snapshot byte and count limits still cover the full collection for keyed
operations. Large change windows, new negotiated limits and expired cursors require
a bounded snapshot. Stores without the necessary capabilities use snapshots. An explicit
unsupported change feed also selects that fallback. Access denials and malformed data
remain errors. Set `UseChangeTrackingForKeyedOperations = false` with a custom provider
that cannot report every committed change or expire its cursor when history is lost.
The generic multi-operation write session continues to use a full snapshot.

See the [TCP record performance comparison](tcp-record-performance-20261220.md) for
fresh clients, repeated operations and full queries.

### Composed repository batches and selective reads

A remote-first `SaveManyAsync` on a local and remote repository keeps its per-item commits.
An earlier item can already be durable when a later item fails. Each write still gets an authorized
lease and revision check. When the plain TCP endpoint supports stable keyed change tracking, the
coordinator can reuse its logical and physical key inventory across individual writes and batches.
Under each new lease it applies committed changes, including its own previous write and deletions,
and fetches the target if needed. A reset cursor or failed write requires a fresh snapshot.
Projected, contextual and encrypted endpoints keep their ordinary validation path.
The coordinator retains no editable object, authorization decision or lease between writes.

For a synchronized local copy, a simple indexed comparison on a direct auto-property with a
constant can use the embedded index for one or several candidates. A remote-first read still checks the authorized
change feed. Local-first misses still consult the remote when available. The local repository
checks its committed generation and the composition layer rechecks the predicate on an isolated
result. A private embedded row can receive its logical envelope directly.
Multiple matches follow the verified inventory order. When index use cannot
be certified the composition keeps the normal selection and reconciliation path.

### Optional keyed read and batch optimizations

`BatchMutationReads` and `UseBatchCommitCursors` default to false. Keyed change
tracking is on by default. To group reads alone, enable only `BatchMutationReads`
and leave tracking on. Start with a contract whose envelope getter is stable and
whose plain serializer and constructors have no side effects.

```csharp
var tuned = options with
{
    UseChangeTrackingForKeyedOperations = true,
    BatchMutationReads = true,
    UseBatchCommitCursors = true
};
```

- `BatchMutationReads` lets a single save, delete or existence check fetch a known
  small record in the same request as the clock and at most one other changed record.
  When several other keys changed, an eligible unchanged target can ride with the
  clock. On the directory path the client refreshes **every** changed key in
  bounded batches under the same lease, including deletions. A changed target
  stays in that refresh. An inline physical-key existence check reads only the
  clock and the requested key, leaving the directory and its cursor untouched.
  With a current key directory, `SaveManyAsync` can verify existing plain records
  in several groups after reserving revisions. Each group fits the negotiated
  key count, frame limit and a 1 MiB estimated response budget, including key and
  record overhead. A record larger than 4 KiB is read individually. For example,
  three small records, one large record and three more small records can use
  two grouped reads and one individual read. A record already verified by the
  current change refresh needs no second fetch.

  The client checks each result in input order under the same lease. Only a size
  rejection can subdivide an issued read. A denied read, a missing value or a
  revision conflict stops the save before the write. A mixed insert and edit,
  imports, projections and unsupported serializers keep their ordinary paths.
  **The write stays atomic.** All edits and the clock still have to fit a
  single negotiated write. The option defaults to `false`.
  The hint is resolved after account and scope admission. The normal size, identity,
  revision and conflict checks still run. This can enable a read before a write
  precondition fails. A grant for one record never grants a different record.
- `UseBatchCommitCursors` lets a compatible host report the two change positions
  bracketing an atomic multi-record save. With a matching starting position the
  client checks the locally encoded envelopes against the intended revisions and
  updates its key, size and revision directory. The next operation still checks
  for changes. Independent searches, subscribers and synchronization keep their own
  positions. This can avoid fetching a whole batch back from the network.

The second option requires an eligible plain serializer, a complete change feed,
keyed reads and a direct journal registration that advertises the [commit cursor feature](tcp-transport.md#discovery-login-and-commit-cursors), such as SegmentCore.
Unsupported peers, stores with wrappers, projections, encrypted data, imports,
deletes and single writes keep the usual refresh. Missing metadata or a different
starting position also keeps the usual refresh. If a write reply is missing or
malformed, reconcile the outcome before attempting another write. Neither setting
changes the durable commit, change feed, record representation or version policy.

### Optional preparation for new batches

The source build adds `UseBatchWritePipeline`. It defaults to `false`.
Use it with the settings above for `SaveManyAsync` calls that insert several
new, plain objects. Only enable it when envelope getters, object constructors,
decoders and lifecycle callbacks are side-effect free. Keep the inputs unchanged
until the call finishes.

```csharp
var inserts = tuned with { UseBatchWritePipeline = true };
```

The client must have a change cursor and negotiate batch commit cursors. After
admission, it can send the first change request, clock read and exact revision
reservation together on the same exclusive lease. Each command keeps its own
request ID, validation and authorization. The client waits for a valid reply to
each request and finishes change reconciliation before sending any mutations.
A reset can still require more reads. The client discards an unclaimed reservation
when the lease ends. Updates, imports, single saves, projections, encrypted
records and unsupported providers use the existing path.

When both the serializer and lifecycle support independent reads, the client
can verify the submitted bytes while waiting for a reply. That can run object
constructors even when a batch is subsequently rejected or its reply is lost.
Publishing edits requires success. Advancing the local directory also requires
complete verification and a receipt matching the starting cursor. A failed
local verification leaves the directory for normal catch-up. An uncertain
commit still needs reconciliation. This option changes neither the stored
representation nor the TCP frame schema.

Use the [phase events](record-batches-and-tcp-tracing.md#interfacedb-transport-phases)
to compare the number of client writes and the time spent in verification.

Check the serializer's `IStableIndexValueDecoder.SupportsRetainedIndexValues`
before comparing timings. The built-in plain MessagePack decoder enables this
capability. Protobuf opts out by default. Only enable it on a deterministic
mapping whose index values remain valid until a committed change. Contextual
and key-rotation decoders keep their normal checks. A three-request client
`FrameWrite` during insert preparation confirms that the controls travelled
together. Each command and the final durable commit still need their own reply.
The [benchmark profiles](../StorageBenchmarks.Transactions/ProductionGate/SQL_COMPARISON.md#measuring-typed-batch-inserts)
record the actual path for each call, including a short final batch.

### Concurrent updates to different records

Use this option when several authenticated clients frequently update distinct
records in the **same shared dataset**. One client still uses one private
connection. An idle connection never holds an update slot. The default admits one writer
at a time in a scope. Committed reads operate independently of this setting. This feature requires matching builds.

```csharp
// Start with a direct, shared journal registration and a Provider login.
var shared = registration with { MaximumConcurrentUpdates = 8 };
var host = hostOptions with
{
    Stores = [shared],
    AllowConnectionLogin = true,
    MaximumRepositoryLeaseWait = TimeSpan.FromMilliseconds(100),
    MaximumInlineReadWait = TimeSpan.FromMilliseconds(100)
};

var client = options with
{
    Connection = options.Connection with
    {
        UseConnectionLogin = true,
        UseInlineReads = true
    },
    UseChangeTrackingForKeyedOperations = true,
    BatchMutationReads = true,
    UseConcurrentUpdates = true
};
```

The example assumes one registered store. Preserve any other registrations
on a multi-store host. The wait settings and inline reads are optional. Choose
waits from the application's latency budget. Set the width to 1 on the host
to serialize writers, or disable `UseConcurrentUpdates` on a client
to opt that writer out. No data conversion is required.

- A warm `SaveAsync` can propose one existing key when using a plain serializer
  that supports stable index values. The client still checks the current
  revision and uses its configured serializer. Each caller receives only
  its own result after durable storage succeeds.
- Different keys may prepare from the same committed state and publish in
  one atomic transaction. The host never waits for an empty slot to fill.
  It waits for admitted participants to complete preparation or withdraw.
  A slow participant can therefore delay peers. Edits to the same key
  run in order, so a stale edit still follows the normal conflict rules.
- Use `SaveManyAsync` for a change that must span several records. Each
  `SaveAsync` remains a separate operation with its own outcome. Inserts,
  deletes, imports, multi-record saves, projected records and unnegotiated
  operations retain exclusive write leases. Change-feed positions can advance
  by several keys per transaction. Subscribers must read from their own cursor.
- Keep existing identity, tenant, encryption and projection settings. The
  current implementation limits grouped updates to a direct shared journal.
  An incompatible host registration fails on startup.
  [Host restrictions and verification](tcp-transport.md#concurrent-update-leases)
  cover the exact setup.

The client can send eligible requests and their control frames together. It still validates
each reply independently. See [what changes on the wire](record-batches-and-tcp-tracing.md#what-changes-on-the-wire)
and the [trace event reference](record-batches-and-tcp-tracing.md#reading-the-counters).

### Reusing a connection

Keep one `TcpRepository<TContract>` instance per signed-in account and configured store. Dispose
it on sign-out or an account change. With matching builds, the repository can keep one idle
TCP/TLS connection between sequential calls. This also applies to the remote repository in a
local/remote setup. No connection is lent to a different repository. Subscriptions use dedicated
connections. Initial discovery uses a separate connection by default. A typed password
client can opt in to [discovery login](native-account-authentication.md#optional-login-per-tls-connection). The low-level `TcpEncodedEnvelopeStore.ConnectAsync` API still holds
its writer slot until disposal, expiry or failure. A committed view can still read
a published generation during that session.

1. The client resolves the route and supplies current credentials on every admission by default.
   With an [opt-in password login](native-account-authentication.md#optional-login-per-tls-connection),
   only a previously authenticated socket can resume its original account. The host
   checks authentication, permissions, the contract and the approved data scope before granting
   the lease. A refreshed JWT for the same user can use the same connection. Removing permission
   or switching to another account in the same family cannot inherit an earlier grant.
2. The host lets admitted work finish and releases the store or partition lock before confirming
   release. An idle connection retains no revision reservation. A different device can write
   immediately. The next call checks revisions and reads current data as usual.
3. A missing or incorrect release reply discards the connection. A confirmed write stays
   confirmed. A missing **commit** reply still requires reconciliation. The client never
   automatically replays a storage command.

Typed operation connections negotiate `idb-lease/7` through TLS application protocol
negotiation (ALPN). The hello selects the intersection of the two peers’ capabilities.
These include search, keyed reads, connection login, batch commit cursors and
[concurrent updates](#concurrent-updates-to-different-records). The agreed login may
also carry the first eligible inline read.
A host must authorize the applicable
read and batch capabilities before the repository can fetch a record and its clock together
or refresh multiple changed keys in one request. Without the capability the repository keeps
its individual reads. Only a size rejection can split a batch into smaller reads.
Without agreement the connection ends after the operation. TLS validation and the configured
authentication mode remain mandatory. The host also declines reuse when it cannot identify a
stable account. Adjust either end independently to restore a connection per operation.

```csharp
var oneShot = connection with
{
    ReuseRepositoryConnections = false, UseConnectionLogin = false,
    UseDiscoveryLogin = false, UseInlineReads = false
};
var noIdleConnections = hostOptions with { MaximumIdleConnections = 0 };
```

By default `ReuseRepositoryConnections` is enabled. The host allows at most
`MaximumConnections - MaximumSubscriptions - 1` idle transports (7 with the default 16 and 8).
An explicit idle limit must fit that budget. Reuse is disabled when no idle capacity remains.
An idle transport counts against the physical connection budget and can occupy a relay tunnel.
The host retires it after `IdleTimeout` or earlier to keep time for the next operation.
Renewing a token never resets `MaximumSessionLifetime`. There is no idle data polling.

When sizing a host, count the independent repository instances that need to keep
a connection, including those on the same device. If all idle slots are occupied,
an extra repository may need a fresh login between discovery and its first operation.
With the built-in account provider, even successful password checks count toward
`AttemptsPerMinute`. A burst of otherwise valid sign-ins can then receive `Busy`.
Compare the number of new connections and credential requests with the number of
clients starting up. Allow room for new operations and subscriptions. When capacity
is tight, stagger initialization and keep each caller's repository alive for its scope.

### Inline reads on an authenticated connection

For a typed repository with [login per TLS connection](native-account-authentication.md#optional-login-per-tls-connection),
the client can send a read together with a request for the next storage lease. Both
peers must negotiate `idb-lease/7`. The host must enable `AllowConnectionLogin` in
`Provider` mode. The following example starts with existing options for one account
and alias. These client settings are independent of the store's transaction protocol.

```csharp
var readOptions = options with
{
    Connection = options.Connection with
    {
        ReuseRepositoryConnections = true,
        UseConnectionLogin = true,
        UseInlineReads = true
    },
    UseParallelSnapshotDecoding = true,
    StoragePolicy = options.StoragePolicy with { MaxReadConcurrency = 4 }
};
```

`UseInlineReads` defaults to false. Enabling it requires `UseConnectionLogin`.
The first operation on each new connection follows normal admission. A later call
can attach either a keyed read of a record and its clock or the first page of an
eligible server search. Projected records and repositories with scope-specific encryption
keys use ordinary admission. Only an already authenticated socket with matching account,
scope, alias, manifest, capabilities and limits can carry the request. The host
checks the current login, grants and data policy again and checks access after
the read. Keep `UseServerSearch = false` if search arguments must stay on the client.

- `ExistsAsync(saved)` can use the same clock-and-record read when
  `BatchMutationReads`, `UseChangeTrackingForKeyedOperations` and inline reads are
  enabled. Pass an object with a stable physical envelope key. The ordinary
  existence check still decides the answer. A deleted record returns `false`
  even if another record shares its logical key. This point read leaves the
  directory and its change cursor alone. A missing envelope, unavailable
  capability or insufficient batch width keeps the ordinary path.
- Eligible searches, initialization and plain snapshot queries request the keyed-read
  capability for the next lookup. This keeps a search followed by `GetByRecordIdAsync`
  eligible for inline admission. The host decides again at each admission. This request
  alone never enables commit cursors or concurrent updates.
- A complete inline result releases the host lock after the reply bytes are owned.
  Another writer may proceed while the client is still validating its detached snapshot.
  The client waits for confirmation of release before returning the socket to idle use.
- A continued or cleanly declined search keeps the lease for the next page or a bounded
  fallback. On a shared read lease, an explicit size rejection of a clock and record
  pair permits just the clock followed by the original record, each checked again.
  Denial or an invalid reply fails the operation. Losing the connection after
  sending an attached read never triggers an automatic replay.
- Without inline reads the request sequence is unchanged. Writes, discovery, subscriptions
  and JWT authentication keep their existing paths. An attached lease carries no
  cross-connection token and is never shared with another client.

See the [wire sequence and timing notes](tcp-transport.md#inline-read-sequence).
When clients often use the same scope concurrently, the host can optionally
[wait briefly for a busy lease](tcp-transport.md#short-waits-for-a-busy-scope).
Use `MaximumInlineReadWait` for an attached read and `MaximumRepositoryLeaseWait`
for an ordinary lease renewal with no attached command, including before a save.
These limits apply to competing leases, including [concurrent updates](#concurrent-updates-to-different-records).
A committed view does not queue for a writer slot.
Start with zero and monitor busy responses, connection slots and login cost
before changing either limit.

TLS certificate validation runs at the physical handshake. If the application rotates its trust
policy, dispose and recreate affected repositories to force a new handshake. Use the one-shot
setting if your trust callback must run for each operation. The client resolves routing again
before reuse and discards an idle socket when the selected endpoint changes.

See [transport limits](tcp-transport.md) and the [pooling roadmap](roadmaps.md#proposed-tcp-connection-reuse-and-optional-pooling).

## Data access policies

[Query access policies](query-access.md) let a host reject searches on restricted fields. Configure client-side policies separately for searches that run locally. Record projections and data access rules remain essential for confidentiality.

Use `TcpStoreRegistration.AccessPolicy` to inject an `IDataAccessPolicy` for each registration.
`SubjectDataAccessPolicy` isolates users; `ClaimDataAccessPolicy("groups")` shares a partition among
members of one authorized group; `UnrestrictedDataAccessPolicy.Instance` shares the whole authorized
alias. A null policy inherits `DefaultAccessPolicy`; if neither is supplied, there is no data partition.
JWT/certificate authentication and alias admission continue to apply in every case.

For tenants, use `ClaimDataAccessPolicy("tenant_id")`. When a stored `TenantId` must also match
the token on saves, declare `[StorageAccessClaim("tenant_id")]` on that interface property and
register `ContractDataAccessPolicy<T>` on the host using the configured serializer. This adds
server write validation and automatic exact indexing, while reads use the approved partition.
See [tenant ownership and DI](data-access-policies.md#declaring-ownership-on-the-stored-interface).

Clients can set `RequestedScope` to select a group, while the server verifies membership. They no
longer request subject/shared capability flags. See [the complete policy guide](data-access-policies.md)
for DI examples, permissions, scope approval, offline composition and breaking-change migration.

Disposable subscriptions are bound to the same resolved scope as storage operations. Policy and
alias authorization are rechecked before notification delivery. The client owns reconnection and
registration; there is no data polling. Different accounts retain separate local cache identities,
even when their server data is shared. Policy changes never automatically reassign cache contents
or queued writes to a different scope.

Returned entities carry revisions. A later save reloads current state under a new lease and checks
that exact revision. Two clients updating the same revision produce one success and one
`WriteConflictException<TContract>`. Its `ReadCurrentAsync` opens a fresh operation and can return
a newer revision or null after deletion. Reuse the saved entity for updates; a fresh DTO is an insert.

Envelope mutations and a private revision-clock record commit in one atomic batch. The clock
survives deletion and host/container recreation. Success acknowledges durable engine completion.
`RemoteRepositoryCommitOutcomeUnknownException.AttemptedRevisions` exposes the attempted keys
and revisions (null for deletion), including insert keys whose envelopes were not published.
Read fresh state and reconcile before another mutation. Later writes/deletion can prevent proving
the historical outcome. There is no automatic mutation replay or durable deduplication.

## Application integration

Install the client package from NuGet.org and keep the same version on the host.

```powershell
dotnet add package InterfaceDB.Transport --version 1.0.0-preview.24
```

Keep the application contracts, configured serializer, property indexes and ordinary
`IRepository<T>` calls. Supply an explicit runtime type allowlist. If you enable
[server-side search](#server-side-search), deploy compatible index declarations on both ends.

For JWT, adapt the application's existing signed-in user token store.

```csharp
using Idb.Authentication;
sealed class UserAccessTokenProvider(
    Func<CancellationToken, ValueTask<string>> getCurrentUserAccessToken) : IAccessTokenProvider
{
    public async ValueTask<AccessToken> GetAccessTokenAsync(CancellationToken token = default)
        => new(await getCurrentUserAccessToken(token));
}
```

The function retrieves/refreshes the **user access token** through the existing OAuth/OIDC SDK.
No service-account secret belongs in a native app. Login and its UI remain application work.

```csharp
using Idb.Transport;
using Idb.Transport.Repositories;

var options = new TcpRepositoryOptions<IMyContract>
{
    Contract = new ContractConfig(),
    RuntimeTypes = new(typeof(ContractImplementation)),
    Connection = new()
    {
        Host = "storage.example.test", Port = 7443, StoreAlias = "my-contract",
        Manifest = manifest, // Exact host compatibility identity.
        AuthenticationMode = TcpStoreAuthenticationMode.JwtBearer,
        TokenProvider = userAccessTokenProvider
    }
};
await using var repository = new TcpRepository<IMyContract>(options);
```

`AddTcpRepository<TContract>(options, databaseKey)` registers keyed `IRepository<TContract>` and
`ITcpRecordReader<TContract>` services with unkeyed defaults if absent. Both resolve to
the same TCP instance for that key. Use a singleton in a service provider
owned by one signed-in account, dispose asynchronously on logout, and never share it across users
in a server application. Explicit construction/disposal is also supported.

For several logins in one host, [register a scoped TCP repository](dependency-injection-lifetimes.md#one-login-per-scope)
with `AddScopedTcpRepository<TContract>`. Each login owns its connection state, account binding,
serializer by default, and any subscriptions. Open a fresh scope when the account or approved
partition changes. Dispose the previous scope asynchronously.

The repository pins the first token's issuer/subject to guard account switching. Same-account
refresh is accepted; a different account needs a new repository. This client parse supplies no
authorization. The server independently validates every lease. Retain TLS chain, hostname
and server-authentication checks when configuring a private CA.

## Reusing the configured envelope serializer — preview.11

The client-side envelope configuration below applies to the opaque protocol.
With [record access](tcp-record-access.md), register the storage serializer on the host.
Both ends share an explicit view and edit schema. An independently encrypted managed cache
can use a separate set of device keys.

From preview.20, the [scoped key option](scoped-encryption.md) wraps the
plain serializer after the host approves the dataset. The registration below describes
the existing manual configuration.

TCP now resolves a configured `IObjectSerializer<TContract>` instead of constructing a
MessagePack serializer for every operation. Existing callers keep the MessagePack default.
The serializer must also implement `IRevisionObjectSerializer<TContract>`.

For direct construction, set `TcpRepositoryOptions<TContract>.Serializer` to the fully
configured serializer. TCP borrows it and does not dispose it. With dependency injection,
register one serializer under the TCP database key before `AddTcpRepository`, or explicitly
select a serializer already registered for storage:

```csharp
services.AddKeyedSingleton<IObjectSerializer<IMyContract>>("local", serializer);
services.AddSegmentCoreRepository<IMyContract>(localConfig, encryptor: encryptor,
    runtimeTypeAllowlist: allowedTypes); // localConfig.EnvelopeDICacheKey == "local"

services.AddTcpRepository(tcpOptions, databaseKey: "remote", serializerKey: "local");
```

The local provider and TCP share that exact instance. Different format implementations can
be registered under different keys. A selected key must resolve exactly one serializer;
missing or duplicate registrations fail. An explicit `serializerKey` never falls back to
MessagePack. Choose either an options-supplied serializer or a DI-supplied serializer.

The selected format identity is `SerializerEnvelopeFormat`; its default preserves
`IDB6-TCP-Repository-v1`. For another format, explicitly supply its serializer and matching
`Connection.Manifest.EnvelopeFormat`. The server manifest must match too. The format name
is configuration, not code attestation. The deployed server version validator/migrations
must understand the selected format. New formats have distinct cache identities; existing
default-format cache identities remain unchanged.

For encryption, supply a fully configured `IContextualObjectSerializer<TContract>` using
the same `IEncryptor` instance as `tcpOptions.Encryptor`. The public
`EncryptingObjectSerializer<TContract>` can now wrap any revision-aware serializer.
Configuration fails if an encrypted repository receives a contextless serializer or a
different encryptor policy. Authenticated context stays specific to each storage location;
sharing a serializer does not make encrypted files transferable across locations.

TCP applies the smaller of its storage policy and negotiated payload limit before custom
deserialization and after serialization, and retains its aggregate snapshot limits.
Shared serializer instances must support concurrent callers. Custom serializers are trusted
code and remain responsible for safe decoding and runtime-type restrictions.

Built-in version migrations remain MessagePack-specific: another format requires its own
verified migration implementation. TCP control frames still use their existing MessagePack protocol independently
of envelope payload encoding.

This abstraction is implemented in source; no Preview 11 publication or new serializer
implementation is included in this change.

## Host and Keycloak

Use the [typed sample](../samples/InterfaceDB.TcpRepository.Client/README.md) on a **new alias and
volume/directory**. Both sides explicitly select `JwtBearer`. The profile example requires subject
isolation. To build a group repository, configure a separate typed registration with a membership
or claim policy and matching write rules. The client binds to the approved scope. Use matching
builds and frame version 4 on both ends.

Issue user access tokens with the exact realm issuer, stable nonempty `sub`, a dedicated database
audience (for example `interfacedb-storage`), approved scope (for example `interfacedb.storage`),
configured signing algorithm, expiry and access-token discriminator.

A dedicated database audience can be added to the existing user token with an authorized audience
mapper/client scope; it need not introduce a second login. A separate public native client is
another option. The library does not accept an unrelated API audience as a substitute.

Preserve Keycloak's `basic` scope/subject mapper. Omitting it from an imported client can produce
user tokens without `sub`; see the official [Keycloak migration notes](https://github.com/keycloak/keycloak/blob/main/docs/documentation/upgrading/topics/changes/changes-25_0_0.adoc).
Tokens without a subject are deliberately rejected.

The application owns parent/child associations, device permissions and cross-account sharing. A child device principal does not
inherit its parent's partition. Delegated access needs an application-owned authorization boundary.

The [typed profile sample](../samples/InterfaceDB.TcpRepository.Client/README.md) enables record
access. Its host validates the display name and owns the counter. A manifest checks compatibility.
The host must authorize every operation independently of the client build. An opaque encoded store
still accepts application bytes, so domain validation there requires an application service. A
`VersionedTcpStore` validates every live non-clock upsert with its active trusted version module,
including all batch entries before commit, and revalidates an active generation on reopen.
In opaque mode, revision-conflict guarantees depend on cooperating clients. Record access also checks
the expected revision against the stored record on the host before accepting edits or deletes.

## Limits and deferred work

- One host owns a physical volume. Shared stores default to one active session per alias.
  Policy-partitioned stores have one active session per resolved data scope. Every storage
  session stops admitting operations after five minutes by default; in-flight work is cancelled and
  must settle before its lease is released.
  Do not run independent writable instances over the same volume behind a load balancer.
- The default collection limits are 10,000 records and 64 MiB of encoded bytes.
  Opaque snapshots include clock metadata. Record snapshots
  contain only approved views and their transport metadata. Materialized objects/indexes and
  transport buffers need additional memory. No throughput/mobile-device qualification is claimed.
- Writes exceeding configured snapshot limits fail before dispatch. The host also rejects new keys
  before the SegmentCore total capacity (100,000 by default) or authorized-partition capacity
  (10,000 by default) is crossed. Existing keys remain readable and overwrites/deletes remain
  available at capacity. Keep client snapshot limits consistent with the server partition capacity.
- Default transport batches contain 64 items including one clock record: up to 63 entities.
  Negotiated smaller limits and frame/payload ceilings apply; batches are not silently split.
  Policy partition prefixes consume 71 physical UTF-8 key bytes; the host advertises the remaining budget.
- A stale idle socket can be replaced once during ordinary admission on a clean close or socket
  failure if no read was attached.
  A rejected `Busy` admission retains its bounded backoff. Authentication denials, TLS validation
  failures and malformed frames are never retried as a stale socket. Predicates can run while a lease is held. Keep them fast
  and avoid nested calls to the same repository. `SubscribeChanges` supplies a separate disposable push listener.
- Exact manifests/versions are required. Use `EnvelopeFormat = "IDB6-TCP-Repository-v1"` and align
  `ContractVersion` with `ActiveVersion`. Editing a manifest does not migrate raw/local data.
  Remote migration needs separately staged, verified targets and explicit cutover.
- Direct `TcpRepository<T>` does not perform remote migrations. `VersionedTcpStore` supplies trusted server startup migration. Retained editing, per-entity event snapshots and distributed domain merging remain unsupported.
- Keycloak password acquisition is confined to disposable test users in an isolated test realm.
  It verifies real user JWTs and storage, not browser PKCE/native login. The app owns its login flow.
- Total/per-subject quotas are implemented; deployment sizing, backup operations, cloud and intended-device qualification remain application/operator work.

## Pub/sub and reconnection

```csharp
await using var changes = repository.SubscribeChanges(async () =>
{
    // Refresh the application's display from the remote database.
    var current = await repository.QueryFirstAsync(_ => true);
    // Dispatch current to your application/UI using its own lifetime and threading rules.
});
await changes.Ready; // Registration is acknowledged before the initial catch-up read.
var initial = await repository.QueryFirstAsync(_ => true);
```

The first callback requests catch-up. Later callbacks are coalesced current-state hints; they
do not contain every intermediate event or create a local database. Observe `Completion`
and handle its failure; `DisposeAsync` drains the listener and can surface the same failure:
disconnect, token expiry, authorization failure or a callback error ends the subscription.
Dispose it, obtain a fresh token if required, explicitly register again, await `Ready`, and
refresh from remote. Use bounded backoff for connection failures. Healthy subscriptions
perform no storage polling. Disposing the repository also stops its subscriptions.

## Server versions

`VersionedTcpStore.OpenAsync` selects the latest trusted version deployed on the server.
It migrates into a separate generation, validates records and publishes the active pointer
before the host accepts requests. Failed upgrades preserve the original generation.
A populated, unversioned root cannot be adopted by the versioned host. Preserve
it under its original configuration and take a verified backup before deployment.
The sample host accepts an operator-deployed `ITcpStoreVersionModule`; inspect its configuration
and module-loading code in the [host](../samples/InterfaceDB.TcpStore.Host/Program.cs).

`TcpEncodedEnvelopeStore.DiscoverAsync` authenticates and returns the server manifest. The
application must have matching contract/serializer code and construct matching options before
access; no client-supplied migration code runs on the host. Deploy clients that understand the
current and next baseline before upgrading the server. A direct client with an incompatible
manifest receives `IncompatibleManifest`; it cannot silently use local data or upgrade itself.

## Optional segmented change journal

For long retained change feeds and small batches, the segmented layout can reduce the history bytes rewritten by each commit. The data and history still commit atomically. Short histories can stay in a single record.

The direct SegmentCore and journal store `OpenAsync` methods use `ChangeJournalLayout.Automatic`. If older servers may open a new store, choose `Preserve` explicitly before the first write. Older servers cannot read a split history. `VersionedTcpStore` uses `Preserve` so a schema migration alone does not change the history format.

| Layout | Effect |
| --- | --- |
| `Automatic` | Remembers the decision for an eligible new store with the first committed change. On reopen the decision also covers users and partitions added later. A populated store without this decision keeps its current layout. |
| `Preserve` | Keeps existing split histories and uses a single document for new or existing single-record feeds. |
| `Segmented` | Allows a long history to split on a subsequent write, including in an existing store. |
| `SingleRecord` | Consolidates a split history on the next mutation of each affected partition. |

The choice is made when the server opens the store. An eligible empty store can close without writing anything. Its first actual change records the decision atomically with the data and history, even if the feed is still short. Restarting after one write or adding a new account after several restarts keeps that choice. The client cursor format stays the same.

Read `store.JournalSelection` or use `IChangeJournalDiagnostics` to see `Requested`, `Effective`, `Reason` and `RecordedOnOpen`. These describe the last open. A selected `Segmented` layout permits a split when needed. It does not mean every partition has already split. The `InterfaceDB-Transport-Phases` event `HistorySelection` reports just the first three codes.

A short retention window, missing provider limits or a smaller capacity can cause `Automatic` to use `Preserve`. That keeps already split histories readable. Increasing capacity on a later open permits new splits again if the store has a recorded decision. For an older populated store, select `Segmented` explicitly on each open if you want to enable new splits.

To opt in explicitly with SegmentCore, choose the layout when opening the store.

```csharp
await using var store = await SegmentCoreEncodedEnvelopeStore.OpenWithJournalLayoutAsync(
    path, ChangeJournalLayout.Segmented, retainedChangeCount: 2048);
```

For Titan, use the same layout with the block store's journal factory. The example assumes a configured `path` and a reference to the block storage provider.

```csharp
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;

await using var store = await JournaledEncodedEnvelopeStore<BlockRecord, long>
    .OpenWithJournalLayoutAsync(
        new BlockStoreFactory().Journal, path, new BlockStoreOptions(),
        ChangeJournalLayout.Segmented, retainedChangeCount: 2048);
```

Reserve room for the history head and a possible second record per partition, plus one decision record for the entire store. For `N` configured enumeration keys, automatic selection budgets `3N + 1` records and three extra batch entries, including room for conversion. It also checks key and byte limits at open. Titan, Orion, Atlas and SegmentCore advertise these limits. A provider can return `null` from `IDurableWindowedJournal.WriteLimits` to keep the conservative default. The store still enforces its actual write limits. Logical retention limits stay the same.

### What gets verified on each read

The store checks the current tail every time. It validates the base and tail against the same committed view, including the partition, epoch, sequence and retained entry count. A cursor pinned to an earlier view continues to see the records from that view.

Titan can reuse a previously verified base while all of its immutable, checksummed pages remain in the page cache. Each reuse checks the store, key, exact committed record location and identity of the journal's private byte buffer. That check takes constant time after locating the record, regardless of its length. It avoids scanning the base bytes again. A rollover requires a new verification. The first read after opening, an evicted page, a disabled or undersized cache, or loss of the decoded journal entry also requires normal verification. A proof does not pin pages or keep an expired cursor alive.

This optimization applies only to the base of an already segmented Titan feed. It needs no additional configuration. Other providers, including SegmentCore in the example, continue to verify the base through their usual record readers. A cold read can still visit the entire retained history. The TCP HistoryRead event counts journal byte reads and omits successful reuse of a resident base.

The decoded journal cache admits a base or tail with at most 8,192 entries and 1 MiB of encoded data. Each store keeps at most eight such parts with a combined encoded size of 2 MiB. A base and its tail occupy separate slots. Decoded objects and the provider page cache consume additional memory. These cache limits leave the configured retention count unchanged. See the [journal measurements](performance-results.md#planner-journal-and-tcp-search) for warm reads and disabled-cache behavior.

### Compatibility

**Upgrade every server that may open the store before allowing split histories.** Older binaries reject split feeds. To revert, select `ChangeJournalLayout.SingleRecord`, commit an actual change in each affected partition and verify the conversion, or restore a compatible backup. Opening a partition or saving an unchanged object that gets skipped leaves the layout unchanged. A successful `SingleRecord` mutation retires the store-wide decision. You still need to convert every split partition before downgrading. The previous server can ignore the decision on its own, but it will not honor it when creating a new partition.

## Verification

Run `dotnet test InterfaceDB.Transport.Tests -c Release` for online CRUD, revision conflicts,
authentication, isolation, serializer selection, push lifetimes, server migrations and limits.
Explicitly run `tests/InterfaceDB.Authentication.KeycloakTests/run-typed-tests.ps1` for isolated
Docker/Keycloak qualification and `tests/InterfaceDB.Transport.DockerTests/run-tests.ps1` for
storage/migration qualification. These use their own test resources.

## Server-owned revisions (preview.15)

The host protects `.idb-remote-repository-clock-v1` in every authorized data scope, independently
of the selected data policy. It denies direct and batched client mutations of this reserved key.
`ReserveRevisions` uses an existing request frame with `PageSize` as the bounded reservation
count; optional eight-byte `Payload` identifies an explicitly authorized imported revision.
Responses carry the first and last assigned revisions. The session owns the reservation until its
next record commit, which atomically includes the high-water mark. Closing the session
or rejecting the data write does not publish its reservation.

The server does not deserialize domain records or need their encryption keys. The configured
provider must support atomic batches. The default remote write commits the record and clock
durably in a single batch with one additional reservation round trip. In the explicit
[early acknowledgement mode](#when-a-remote-save-succeeds), a crash can discard both
the record and its latest revision. Read-only sessions need no reservation grant.
An uncertain commit retains the existing outcome-unknown error and reconciliation requirement.

Normal saves need no extra configuration. To preserve external revisions through
`SaveWithExtensionMetadataAsync(... EnvelopeRevisionAction.Import ...)`, inject an implementation
of `IRepositoryRevisionImportPolicy` into the store registration's `RevisionImportPolicy` property.
Its `AuthorizeImport(DataAccessContext, DataAccessScope, long)` method receives the validated
caller and the server-approved scope. Permit only trusted migration/replication identities; never
return true just because an arbitrary client supplies a revision or requested scope. Null denies
remote imports before storage changes. Local repository imports are unchanged. This preserves
far-future imported revisions without imposing an arbitrary device-clock limit; ordinary saves
then advance beyond the imported revision, even after restart or wall-clock rollback.

For example, register an application-owned policy at the composition root and inject it into
only the intended alias:

```csharp
services.AddSingleton<IRepositoryRevisionImportPolicy, TrustedMigrationImportPolicy>();
var registration = new TcpStoreRegistration("people", manifest, store)
{
    AccessPolicy = tenantPolicy,
    RevisionImportPolicy = serviceProvider.GetRequiredService<IRepositoryRevisionImportPolicy>()
};
```

`TrustedMigrationImportPolicy` is your implementation of the interface, using your validated
identity claims and the authorized scope. The database does not invent a universally privileged
claim name. Omit the property when remote revision-preserving imports are unnecessary.

This authority protects repository metadata, not the contents of opaque records written by a
caller already authorized to replace them. It cannot attest to revisions hidden inside arbitrary
custom ciphertext. Keep data policies and application validation in place. An already corrupt or
exhausted clock is not reset automatically: stop writers, reconcile authoritative data and restore
or migrate under trusted host control. Resetting its floor could reuse existing revisions.

Upgrade clients and hosts together during a controlled write pause. Typed writers
negotiate `ReserveRevisions`. The host rejects client-maintained clock writes.
Check both the [storage format](current-runtime.md) and [encryption](security.md)
before selecting an existing database.
