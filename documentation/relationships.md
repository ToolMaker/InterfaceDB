<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Querying across independent repositories

**Availability.** Local relationships started in `1.0.0-preview.19`. The checked projection and remote snapshot examples use the current source. Use matching builds of the core and provider packages.

In the current source, both sides of a relationship use [indexed filters](indexed-filters.md). Declare `[SearchIndex]` on every member used by source or target predicates, including `IsOpen` and `Region` in the example below. A private join index alone does not authorize a general filter. LINQ `Where` on the returned pairs runs in the caller.

A [property index](indexes.md) belongs to one store. A relationship can reuse those indexes and maintain a private local lookup. With [remote snapshots](#link-a-tcp-or-composed-repository), the calling process matches authorized rows from the named repositories. [TCP search](tcp-repository.md#server-side-search) can narrow one authorized alias at a time.

An invoice can retain the customer's region at purchase while your application asks which invoices belong to customers who live in Gauteng today. Keep the invoice and customer as separate stored objects, then describe how to match them at read time. A change in one repository never triggers an implicit save, delete, cascade or notification in the other.

Run the [complete .NET 10 example](../samples/InterfaceDB.Relationships/Program.cs) from the repository root.

```sh
dotnet run --project samples/InterfaceDB.Relationships -c Release
```

The sample stores invoices in SegmentCore and customers in Atlas. After the customer moves to the Western Cape, the invoice still shows Gauteng at purchase. The example checks the original revision again after deleting the customer. Each run uses a new temporary store and cleans up its own data.

## Declare a relationship on the interface

The following example assumes two independent [configured repositories](configuration.md) with the registration keys `orders` and `customers`. Their interfaces implement `IStoredContract<T>` and declare `[StorageScope]`. The order holds `int? CustomerId` and the customer has `int Id`. Add `[SearchIndex(SearchIndexMode.Exact)]` to frequently used keys for the lowest first-query cost on SegmentCore and Atlas. Existing mappings can use a private index when an exact key index is missing.

For a scalar reference, annotate the property on the **source storage interface**. This example matches `IOrder.CustomerId` to `ICustomer.Id`. The attribute lives in `Idb.Libraries.Abstractions.Attributes`.

```csharp
// On IOrder
[StorageRelationship(typeof(ICustomer), nameof(ICustomer.Id), Name = "buyer")]
int? CustomerId { get; set; }
```

For an embedded interface, give just its key property. InterfaceDB infers the target contract from the property's declared type. In the runnable sample, this matches `IInvoice.AtPurchase.Id` to the current `ICustomer.Id`. A null snapshot matches nothing.

In the source sample after preview.24, the relationship is still declared on the
`ICustomer` interface. The sample's invoice stores the snapshot as a concrete
`Customer` value and exposes it through `IInvoice.AtPurchase`. This keeps the
example independent of serializer attributes. The demo creates a fresh store.
For an existing application that uses a tagged union, keep its tags and encoded
shape until you deliberately migrate the data.

```csharp
// On IInvoice
[StorageRelationship(nameof(ICustomer.Id), Name = "customer-at-purchase")]
ICustomer? AtPurchase { get; set; }
```

Register the **stores** as usual, in either order. With exactly one local File, SegmentCore or Atlas registration per contract, InterfaceDB registers the keyed, scoped `IRelationship<TSource, TTarget, TKey>` automatically. No scan of application assemblies, database migration or separate `AddRelationship` call is needed. The attribute does not register a store or grant access.

Preview.21 also supports [Memory](memory-repository.md). Its named backing repositories are copies of the same dataset, so automatic discovery uses the memory owner once. A second independent repository of the same contract still requires an explicit mapping. With `WriteBehind`, use the memory registration for the latest accepted state. An explicitly selected disk copy may still be catching up.

- `Name` defaults to the annotated property's name, for example `nameof(IOrder.CustomerId)`. Names are case-sensitive and unique across the service collection. Use a stable name like `buyer` for keyed policies or if several contracts have a `CustomerId`. Use that same name for injection.
- The key type is the shared scalar type, lifted to nullable if either scalar is nullable. In the first example inject `IRelationship<IOrder, ICustomer, int?>`. A nullable embedded reference with a non-nullable `Id` still uses `int`.
- Attributes on inherited interface properties are included. Unannotated properties, class implementations and naming conventions never create a link. The same key, encryption and ownership checks apply to both registration styles.
- Automatic discovery chooses only direct local repositories. A second named registration, including a built-in TCP or composed repository, makes the choice ambiguous. Compatibility aliases for a single local registration do not count twice. For custom registrations use explicit DI.

### Select the repositories explicitly

Use `AddRelationship` for multiple stores of the same contract, custom property paths, read limits, or a mandatory policy on otherwise unmarked stores. A relationship from a contract to itself needs two different registration keys. The following is also the complete alternative if you prefer to leave attributes off the interfaces.

```csharp
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Implementation.Extensions;
using Microsoft.Extensions.DependencyInjection;

services.AddRelationship<IOrder, ICustomer, int?>(
    "buyer", "orders", "customers",
    o => o.CustomerId, c => c.Id,
    new RelationshipOptions { MaximumResults = 10_000 });

services.AddScoped<OrderReport>();
```

For the same ordered pair of contracts, an explicit mapping wins if the name matches **or** both property paths match. You can call it before or after registering the stores. Matching paths under a new name leave only the explicit name available. Register any keyed policy and planner under that final name. An explicit name and paths identifying two different attributes are rejected. Other declared links remain active.

### Link a TCP or composed repository

For a local `orders` repository and a TCP `customers` repository, explicitly select both endpoints and grant the relationship access. The [policy example](#access-and-encryption) below assumes both contracts declare the same tenant claim.

```csharp
services.AddKeyedScoped<IRelationshipAccessPolicy, BuyerAccess>("buyer");
services.AddRelationship<IOrder, ICustomer, int?>(
    "buyer", "orders", "customers", o => o.CustomerId, c => c.Id,
    new RelationshipOptions
    {
        AllowRemoteSnapshots = true,
        MaximumObjects = 5_000,
        MaximumResults = 10_000
    });
```

Either endpoint can use TCP or an explicitly scoped local/remote composition with a TCP peer. The common grant is mandatory even for unmarked contracts. An unmarked pair needs a scope identity and no claims. Each remote endpoint must also authorize its own reads. A composition exposes its configured application view, including its normal freshness and synchronization rules. Select direct TCP for the server's view. The relationship never substitutes a cache registration for the selected endpoint.

Each attempt buffers a bounded input from each remote endpoint, then reads the same selection again to compare record keys and committed revisions. A changed inventory discards the attempt. A changed account or rejected grant fails the read. Even `ExplainAsync` performs both reads. No permanent replica or distributed transaction is created. Independent hosts can advance between observations, and the checks cannot detect a change that restores the same keys and revisions. Use this mode for bounded reads where that consistency model is sufficient.

### Check bindings at startup

The built-in DI container creates services lazily. Ambiguous links fail when the attributed source or link is resolved. A standalone store can open without its target, which lets a private cache reuse a contract. Requesting an unresolved link fails. To check all active attribute declarations, including missing targets, call the optional helper on the built provider.

```csharp
provider.ValidateStorageRelationships();
```

This checks registration metadata without opening a store or evaluating a user's permissions. It does not run queries or validate the separately selected `AddRelationship` endpoints. An explicit link checks the actual repository capabilities when queried. `ValidateOnBuild` alone does not run DI factories.

## Query either kind of relationship

Register everything before building the service provider. Each relationship name is unique in the service collection. Both endpoints are resolved by contract type and the exact trimmed, case-sensitive registration key. You can register the same interface several times for different stores. Keep their data roots separate. A relationship is scoped, so inject it into a scoped service or resolve it in a DI scope.

```csharp
public sealed class OrderReport(
    [FromKeyedServices("buyer")] IRelationship<IOrder, ICustomer, int?> buyers)
{
    public async Task PrintAsync(string region, CancellationToken token)
    {
        var query = from o in buyers.Source
                    where o.IsOpen
                    join c in buyers.Target.Where(c => c.Region == region)
                        on o.CustomerId equals (int?)c.Id
                    select new { o.Number, c.Name };

        await foreach (var row in query.WithCancellation(token))
            Console.WriteLine($"{row.Number} {row.Name}");
    }
}
```

Use the declared keys on both sides of the `join`. The nullable lift of `c.Id` keeps both selectors on the same key type. Put filters on `Source` and `Target` before matching. The following calls use the same relationship and can run inside the example service.

```csharp
// One pair per matching order and customer.
var pairs = buyers.JoinAsync(o => o.IsOpen, c => c.Region == region, token);

// One copy of each qualifying order even when multiple customers match.
var orders = buyers.WhereRelatedAsync(o => o.IsOpen, c => c.Region == region, token);

// Inspect which indexes apply and how many keys are expected to be read.
var plan = await buyers.ExplainAsync(o => o.IsOpen, c => c.Region == region, token);
```

Each enumeration makes a new read. A projection runs after the whole bounded read passes validation. Results have no specified order. Apply sorting, paging or further LINQ transforms after the join. These transforms do not lower the underlying work limits. For an existence test, prefer `WhereRelatedAsync` so repeated targets never multiply the source rows.

### Return only permitted fields

```csharp
var lines = buyers.SelectRelatedAsync(
    (order, customer) => new { order.Number, customer.Region },
    order => order.IsOpen, customer => customer.Region == region, token);
```

Register an `IPropertyAccessPolicy` as the repository's `IQueryAccessPolicy` to control which properties an application can read. Both join keys require `Join` permission, including on `WhereRelatedAsync` and `ExplainAsync`. A hidden key or filter is denied by default. Granting the corresponding operation **and** `IsAllowedWhenHidden` permits that specific use. This can disclose matches or counts, so reserve it for a deliberate disclosure decision. Legacy query policies retain their `Exact` check on each key.

- `JoinAsync` and LINQ `join` require full read permission for both rows because the result selector can access either object.
- `WhereRelatedAsync` returns whole source rows. A hidden, unused target field need not prevent a local existence query.
- `SelectRelatedAsync` checks the selected scalar fields independently. Select one direct property or construct a result from direct scalar properties. Entire entities, nested paths, calls and arbitrary expressions are rejected. The constructor runs only after validation.
- A TCP or composed input must permit the full application view received by the calling process, even for an existence query or a narrow projection. A server-projected record must explicitly expose each referenced field. Local projection cannot make a denied remote view readable.

## Choose the right key

| Shape | Mapping | Meaning |
| --- | --- | --- |
| Scalar ID | `o => o.CustomerId` to `c => c.Id` | Current customer. Prefer a stable, non-recycled business ID. |
| Embedded interface | `i => i.AtPurchase!.Id` to `c => c.Id` | The embedded object stays historical. The target supplies the current object. The serializer must know the nested implementation. |
| Interface inheritance | `IContractor : ICustomer, IStoredContract<IContractor>` with `worker => worker.Id` to `customer => customer.Id` | An inherited key can participate in the link. A separate customer must exist. |
| Shared implementation | Register both contracts and map the intended business fields explicitly. | A class can implement two storage contracts. Saving through one registration creates no record in the other. |

`RelationshipDiscovery.Between<IInvoice, ICustomer>()` reports possible interface properties, declared scalar references or inheritance. Pass implementation types such as `typeof(Contractor)` to include shared implementations. This optional inspection helper reports one level of structural hints, including ambiguous property names. It does not register links, scan records or guess from an `Id` suffix. Ordinary repository registration processes `[StorageRelationship]` independently.

- Use one equality key per end. Supported values are signed or unsigned 8-, 16-, 32- and 64-bit integers, GUIDs and ordinal strings. Nullable forms are allowed. Conversions other than lifting the same type to nullable are rejected. Empty strings, zero and `Guid.Empty` are real values.
- Use readable, unambiguous interface properties. Key paths may contain up to eight properties. A missing intermediate object or a null key gives no match. Encrypted fields, excluded properties, storage envelope metadata, method calls and computed key expressions are rejected.
- Distinct stored objects may have the same business value. Two orders and two customers with the same ID produce four pairs, or two source records with `WhereRelatedAsync`. Reusing a deleted business ID will associate the old source with the new target. Use a durable identifier if that would be incorrect.
- Filters support simple scalar contract properties, literals, captured scalar locals, Boolean combinations and comparisons. Keep getters deterministic and side-effect free. Read a clock or a service property into a local before constructing a filter. Calls and arbitrary captured object traversal are rejected. A missing nested path rule applies only to the link. Ordinary C# search predicates keep their existing behavior.

### Indexing a nested customer ID

A link such as `i => i.AtPurchase!.Id` can use a private index on SegmentCore or Atlas. Building it on the first query after each reopen requires reading the stored invoices. For frequent lookups, you can declare the embedded path searchable using the ordinary indexing rules.

```csharp
// On the invoice interface
[SearchIndex] ICustomer? AtPurchase { get; set; }

// On the customer interface
[SearchIndex(SearchIndexMode.Exact)] int Id { get; set; }
```

Marking a complex property includes its eligible scalar members. Review the entire nested object first. Exclude unneeded properties with `[NotSearchIndexed]` where appropriate. These choices also affect ordinary searches, and existing settings may persist index values. If you only want to expose the ID, consider a separate scalar customer ID or keep the private relationship index. Use `ExplainAsync` to check which choice is active. The private index is unavailable for claim-scoped reads.

## Access and encryption

The API runs in a trusted local process. Embedded registrations without ownership attributes can continue without a policy. To require an explicit decision on otherwise unmarked stores, set `RequireAccessPolicy = true`. This permission covers the whole local registration pair unless ownership properties are present.

For ownership separation both interfaces must declare the same set of string claims, including any inherited criteria. For example, use `[StorageAccessClaim("tenant_id")]` on the ownership property of each contract. The property names can differ. Register a scoped policy named for the relationship, or one application-wide policy. Supply a single applicable policy. If more than one policy applies, compose them explicitly.

```csharp
services.AddKeyedScoped<IRelationshipAccessPolicy, BuyerAccess>("buyer");
```

Here `ICurrentAccess` is an application service. Its implementation must validate the actor, authorize the relationship and both named stores, and select one approved scope before returning a grant. Deny on any error. Use a stable opaque subject and permission identifier that changes when the actor, scope or permission boundary changes. Use only trusted ownership values.

```csharp
public interface ICurrentAccess
{
    ValueTask<(string ScopeIdentity, string Tenant)?> ApproveBothReadsAsync(
        RelationshipDefinition relationship, CancellationToken token);
}

public sealed class BuyerAccess(ICurrentAccess access) : IRelationshipAccessPolicy
{
    public async ValueTask<RelationshipAccess?> AuthorizeAsync(
        RelationshipDefinition relationship, CancellationToken token)
    {
        if (relationship is not { Name: "buyer", Source: "orders", Target: "customers" }
            || relationship.SourceContract != typeof(IOrder)
            || relationship.TargetContract != typeof(ICustomer))
            return null;

        var approved = await access.ApproveBothReadsAsync(relationship, token);
        return approved is { } grant
            ? new RelationshipAccess(grant.ScopeIdentity,
                new Dictionary<string, string> { ["tenant_id"] = grant.Tenant })
            : null;
    }
}
```

Supply exactly the declared claims, with one nonblank value per claim. The policy is evaluated before repository access, before retries and once more before accepting any results or plans. Changes in scope or ownership values fail the read. The planner restricts candidates by ownership where possible and checks each materialized row before the application filter. Plans suppress unscoped totals for owned stores. A scan may still read a full local inventory internally. If a shared local inventory or its timing is itself sensitive, use physically separated registrations.

The relationship policy applies only to this API. Direct repository access remains governed by the existing local model. The feature adds no TCP operation and cannot replace server-side [data policies](data-access-policies.md), JWT validation or transport authentication. Unsupported wrappers and remote endpoints without explicit snapshot authorization are rejected. There is no fallback to an underlying store hidden by a wrapper.

Whole-record encryption uses each provider's own serializer and keys. A link adds no persisted plaintext index or joined copy. Ordinary search indexes may persist their own values when configured. Treat existing index files as sensitive and keep confidential fields out of the searchable schema.

## How the planner reads data

| Plan or access | What it does |
| --- | --- |
| `ExistingIndex` | Reuses a compatible exact property index on that registration. Equality filters can inspect posting counts before copying keys. |
| `InMemoryIndex` | Builds a private scalar-to-record index on first use. Only changed keys need repair on a later query. More than 4,096 distinct dirty keys trigger a rebuild. This index is invisible to ordinary search and discarded on close. |
| `Scan` | Filters rows locally when a required authorized index is unavailable. A tenant grant never triggers a new store-wide private key index. |
| `AuthorizedSnapshot` | Reads and validates the selected TCP or composed application view. Ownership-scoped inputs check the grant before applying the user filter and withhold unscoped estimates. |
| `FileSnapshot` | Copies committed bytes under validated File leases. Releases the leases before materializing and matching. |
| `SourceFirst` or `TargetFirst` | Starts with the smaller candidate set, probes the opposite key index and removes keys that cannot have a match. It considers postings with many duplicates. |
| `FilteredHash` | Builds a lookup from the filtered targets and tests each qualifying source. This handles snapshots, missing probes and reads that cover nearly the whole of both stores. |

`ExplainAsync` can initialize storage, capture File data or build a private index. Its counts are candidate estimates before final checks. Null means a count is unavailable or withheld. Plans may change on the next enumeration. An optional keyed `IRelationshipPlanner` can choose among supported strategies from estimates. It cannot access records, override permissions or bypass validation.

A selective key lookup is often cheaper than materializing two broad searches. An empty result, a nearly complete read or a large File snapshot can be faster with ordinary searches if separate read times are acceptable. Test with your own data distribution. The default policy uses hash matching when both candidate sets cover at least 85% of their respective known totals. This is a heuristic.

## Consistency, cost and limits

[Self-healing](indexes.md#what-happens-to-a-stale-match) checks a suspected stale link with the owning repository. A confirmed deletion removes the match. A changed link is refreshed from committed data. Neither action deletes the record on the other side. A change of permissions never counts as a deletion. The engine discards the inconsistent attempt and uses the remaining query budget to try again. With `MaximumAttempts = 1`, a repair may finish without enough budget to repeat the query.

SegmentCore and Atlas mark overlapping writers, publish their committed index changes independently of optional notifications and check both store generations before accepting a result. An overlapping change discards the attempt, including an empty result. A failed index channel removes that index from planning. An uncertain publication fails linked reads until the owning store can be safely reopened.

File requires independent, non-overlapping roots, supported exclusive handles, a common reader and writer coordinator, and all writers using the cooperating File protocol. A watcher can lag, so each linked query takes a fresh inventory. Avoid symlink aliases and external programs that modify payloads without these leases. File writes can wait while snapshots are captured. Finish any pending legacy File migration before querying a mixed-version directory. Different current contract versions in different repositories are fine.

With two supported local endpoints, each validated read describes a view that existed at one point. Remote reads have the separate validation limits described above. Two separately saved changes can still be observed between commits. The relationship has no cross-store transaction or live subscription. Keep existing local or remote subscriptions for individual changes and run a new query when a current view is needed. Removing the relationship registration leaves the stored data and ordinary indexes in place.

Results are buffered for validation even though enumeration is asynchronous. Mutating a returned object does not save it. The same object can occur in several pairs within one result. Use the owning repository for explicit changes and normal revision checks.

For a remote hash join, let `S` and `T` count the input rows processed, and `P` the number of matching pairs. Expected matching time is `O(S + T + P)` for bounded-size keys, plus the providers' read costs. Working space is `O(T + P)` for the target lookup and buffered output, plus one inventory per remote input, provider buffers and any local candidate keys. Validation reads each remote selection again and consumes the original inventory without building another key set. Multiply time and transfer by the number of attempts. For existence checks, output space depends on the number of matched sources instead of pair multiplicity. A remote relationship adds no reads to the ordinary local path.

| `RelationshipOptions` setting | Default | Meaning |
| --- | ---: | --- |
| `MaximumAttempts` | 4 | Initial attempt plus bounded retries, configurable from 1 to 32 |
| `MaximumCandidates` | 250,000 | Keys per candidate set or private index |
| `MaximumObjects` | 100,000 | Materializations per input phase, including a first private build or File snapshot |
| `MaximumResults` | 250,000 | Pairs, or qualifying sources for existence filtering |
| `MaximumKeyBytes` | 32 MiB | Estimated key payload per working set, excluding collection overhead and object size |
| `MaximumSnapshotBytes` | 64 MiB | Encoded File snapshots per input. Each record also honors its repository's size limit. |
| `Timeout` | 30 seconds | Cooperative deadline including initialization, validation and retries |
| `RequireAccessPolicy` | false | Require explicit authorization even without ownership fields |
| `AllowRemoteSnapshots` | false | Enable bounded snapshots and require a relationship policy. TCP snapshot record and byte limits and composition scan limits still apply separately. |

These are work limits. Total process memory also includes the providers, caches, materialized records, index structures and output. Narrow the query and test high fan-out before increasing them. Ordinary repository initialization still follows its own policy. The optional telemetry sink on the source, or the target if the source has none, receives a repository query observation after binding.

| Outcome | Application response |
| --- | --- |
| `RelationshipConcurrencyException` | The stores did not settle during the allowed attempts. Retry later or reduce the work. |
| `RelationshipLimitException` | Inspect `Limit`. Narrow the input or review the bound. No partial pairs are delivered. |
| `UnauthorizedAccessException` | Obtain a valid common grant for both endpoints. A policy exception also stops the request. |
| `NotSupportedException` | Check the key mapping, filter, repository capabilities, File roots or outstanding migration. |
| `TimeoutException` or `OperationCanceledException` | Treat the deadline and caller cancellation separately. |
| Provider fault or unreadable committed data | Follow that provider's recovery process. Never treat a failed read as a missing customer. |

See [configuration](configuration.md), [storage and indexing](storage-indexing-performance.md), [revision checks](envelope-revisions.md) and the [executable tests](../InterfaceDb.Tests/Relationships).
