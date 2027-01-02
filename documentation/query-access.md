<!--
Copyright (c) 2027 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Control which fields a query may use

Use [`IQueryAccessPolicy`](../Idb.Libraries/Abstraction/Services/Indexes/IQueryAccessPolicy.cs) to limit how an application can search. A denied field rejects the entire request. For example, if a user can search a name but cannot search a salary, a filter containing either name **or** salary fails. Allowing the name alone would change the meaning of the query.

## Choose the enforcement point

| Execution site | Configure | What it checks |
| --- | --- | --- |
| Embedded repository | Register a policy in DI, globally or under the repository key. | Scalar predicates, explanations, exact branches, search markers, full text, vectors and ordering. Each side of a relationship checks its key and its own filters. The property policy also checks the returned fields. Notification filters are checked when subscribing. |
| TCP repository client | Use DI or set `TcpRepositoryOptions<T>.QueryAccessPolicy` when constructing the client. An explicit option takes precedence. | The complete client request, including residual predicates and client-side search. An approved record view also limits the fields the client can query. |
| Local plus remote | Configure the component repositories. | Both endpoint restrictions apply to the reconciled view, even when a local index supplies the results. Configure local rules for offline use. |
| TCP server | Supply `TcpSearchOptions.QueryAccessPolicy` when enabling server search. The active `IDataAccessPolicy` may also implement `IQueryAccessPolicy`. | Every field in a server scalar search, before using index statistics or reading candidates, and again on each wire continuation. Both policies must allow the request if supplied separately. |

**Keep private fields out of the authorized record view.** Server search sees only expressions sent to the host. Clients can process any bytes they already have. Opaque encrypted reads, offline reads, retained client indexes, text, vectors and client-side LINQ can run without a server search. A host-only query rule cannot control those operations. Use [record projections](tcp-record-access.md) and enforce [store and partition access](tcp-repository.md#data-access-policies) independently. Restrict full-envelope access where necessary.

## Register the policy

```csharp
using InterfaceDB.Engine.Indexes;
using Microsoft.Extensions.DependencyInjection;

services.AddKeyedSingleton<IQueryAccessPolicy, CatalogueFields>("products");

sealed class CatalogueFields : IQueryAccessPolicy
{
    public bool IsAllowed(in QueryAccessRequest request) =>
        request.Contract == typeof(IProduct) && (request.PropertyPath switch
        {
            nameof(IProduct.Id) => true,
            nameof(IProduct.Name) => true,
            nameof(IProduct.Description) => request.Operation == QueryAccessOperation.FullText,
            _ => false
        });
}
```

Use `AddSingleton<IQueryAccessPolicy, CatalogueFields>()` for a global default. A keyed registration replaces the global default for that repository. Apply any shared restrictions inside that policy. A repository without a policy retains its usual index, record visibility and data access rules. A constant predicate such as `_ => true` has no field to check. Enumeration and storage-key access still require ordinary read permission.

The policy sees the contract, row type, property path, operation and store key. A scalar comparison such as `x.Id == 42` in a required filter uses `Filter`. An explicit exact branch uses `Exact`. Other operations are `FullText`, `Vector` and `Order`. For a restricted property, deny every operation that could reveal information. Nested scalar paths use dots. A string operation on `Name` checks `Name`, even when the expression also uses its length. Predicates must still reference [declared indexes](indexes.md). Query literals are absent from the policy request.

## Protect returned fields and join keys

Implement `IPropertyAccessPolicy` to add field visibility to the same registration. Keep **`IQueryAccessPolicy` as the DI service type**. Existing implementations of `IQueryAccessPolicy` receive the original operations, including `Exact` for relationship keys. They control query use only. Their existing behavior for unfiltered reads is unchanged.

```csharp
services.AddKeyedSingleton<IQueryAccessPolicy, CustomerFields>("customers");

sealed class CustomerFields : IPropertyAccessPolicy
{
    public bool IsAllowed(in QueryAccessRequest request) =>
        request.Contract == typeof(ICustomer) && (request.PropertyPath switch
        {
            nameof(ICustomer.Id) => request.Operation is QueryAccessOperation.Read
                or QueryAccessOperation.Join or QueryAccessOperation.Filter,
            nameof(ICustomer.Name) => request.Operation is QueryAccessOperation.Read
                or QueryAccessOperation.Filter or QueryAccessOperation.Order,
            _ => false
        });
}
```

Suppose `ICustomer` also declares `Salary`. This policy denies `Salary` even when it has no index. A lookup by ID or a query on `Name` that returns a full customer is rejected. A local `SelectRelatedAsync` projection returning only the approved name can succeed when the join key and the other endpoint also pass their checks. An ordinary `JoinAsync` returns both records and needs permission to read both. Remote relationship reads require the entire authorized endpoint view to be readable before transferring it.

| Request | Checks with `IPropertyAccessPolicy` |
| --- | --- |
| Search, filter, order or join | `IsAllowed` must approve the requested operation and `Read` on the path and its parents. A relationship uses `Join` independently on each key. |
| Explicit use of a hidden field | If `Read` is denied, the policy must also explicitly return true from `IsAllowedWhenHidden` for this use. The default is false. This exception never grants permission to return the field or to use a field outside a TCP record projection. |
| Whole result, including an unfiltered scan or key lookup | `Read` must pass for every declared field in the returned view. One denial rejects the request, even for an empty result. |
| Server projection | Only fields included in the approved record view are checked for return. Keep sensitive data outside the view at the host. |

An exception for a hidden key can be useful for a local relationship that projects only an approved name. Limit any exception to the precise contract, field and operation. Even a count, order or match can reveal information about a hidden value.

The whole-row check covers public readable contract properties and fields, inherited declarations, declared indexed paths and the requested implementation type for a typed query. It excludes the storage envelope. Granting a complex property exposes its value as a whole. Deny the containing property if any nested data must remain private. The check uses declared types and does not traverse object graphs, inspect every runtime subtype or redact bytes. Use narrow contracts and server projections when the implementation, envelope or nested values carry additional private data.

## Use authenticated identity on the host

```csharp
var access = provider.GetRequiredService<IQueryAccessPolicy>();
var searchable = registration.WithServerSearch(contract, serializer,
    new TcpSearchOptions { QueryAccessPolicy = access });
```

The server derives `request.Identity` from the authenticated session's `ISecurityIdentity`. This supports JWT and custom login providers. The server passes the approved scope identifier and store alias. A policy requiring an account should reject a missing identity. For example, a policy can check `request.Identity is { } user && user.Memberships.TryGetValue("Groups", out var names) && names.Contains("sales")` before granting access.

Embedded and TCP client code receives no host identity. Inject a trusted current-user accessor into the local policy for caller-specific rules. Singleton policies must be safe for concurrent requests. Avoid mutable shared user state and per-field network calls.

## Timing and errors

The engine checks a page before planning or consulting a bookmark. It reuses structural metadata and recalculates permissions for each operation and stream enumeration. A cached shape never stores an authorization result. Continue to use [`IQueryAccessScope`](query-providers.md) to bind bookmarks to principals, stores and policy revisions. Change the revision when the visible population changes. An embedded property policy checks notification visibility at registration and again before delivery. Recreate subscriptions on identity changes. Use a policy that resolves the intended subscriber when invoked by a background delivery worker.

A property policy adds a pass over the declared fields for each whole-row authorization. With `F` returned field paths and `P` referenced paths, authorization takes `O(F + P)` policy calls for flat fields, assuming constant-time rules. Nested paths also check their parents. The engine caches field metadata in `O(F)` space per declared shape and keeps no permissions or per-result tracking table. With no property policy, the engine skips this discovery and the whole-row checks.

Handle `UnauthorizedAccessException` locally and the `Unauthorized` remote error for rejected server queries. A projected query on a hidden field now fails even if the projected property would have had its default value. The engine never retries a denied server predicate as a permissive local scan. An unsupported operator can still require a client-side recheck on the authorized view.
