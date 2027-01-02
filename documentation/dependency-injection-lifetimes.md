<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB service lifetimes

A container-created singleton belongs to the provider that created it. A keyed singleton also belongs
to one contract and database key. A scope is useful when one host serves multiple logins or
runs independent matches. Creating a new scope for each record would prevent connection reuse.

## One login per scope

A desktop or MAUI app that already builds one service provider for the signed-in account can
keep `AddTcpRepository(options, "remote")`. It shares one repository for that key within that
provider. Dispose the provider asynchronously on sign-out. The existing direct constructor
remains available for applications that manage the lifetime themselves.

For concurrent users in the same provider use `AddScopedTcpRepository`. This example assumes
an options template containing the contract, manifest, TLS configuration and JWT mode.
Register the application's IAccessTokenProvider for the login scope. It must know the signed-in
user when first resolved.

```csharp
services.AddScopedTcpRepository<IMyContract>("remote", sp => template with
{
    Connection = template.Connection with
    {
        TokenProvider = sp.GetRequiredService<IAccessTokenProvider>()
    }
});

// At the login boundary. The application owns the scope for this session.
await using var login = root.CreateAsyncScope();
var repository = login.ServiceProvider
    .GetRequiredKeyedService<IRepository<IMyContract>>("remote");
await repository.InitializeAsync();
// Resolve application services for this login from login.ServiceProvider.
```

In an application with an existing per-login scope, inject the keyed repository directly into
scoped consumers. An HTTP request scope yields one owner per request. For longer reuse, keep
an explicit scope for the authenticated login and dispose it on logout. A new scope does not
identify the caller by itself. The application must supply that login's own token or credentials
provider. Never close over a mutable global current user.

- The options factory runs on first resolution for a key in each scope. Scoped registration
  rejects resolution from the root of the built-in .NET container even with validation disabled.
  Enable `ValidateScopes` and `ValidateOnBuild` in development to catch other lifetime mistakes.
- The keyed repository, record reader and metadata repository are views of the same owner.
  Unkeyed defaults use the first registration. Use keys explicitly when combining stores.
- Supply either one serializer in options or one keyed serializer in DI. A shared serializer
  must be safe for concurrent callers and contain no account-specific secrets or mutable state.
  Without an override the scoped registration creates a serializer per login. Pass
  `registerKeyMigration: true` only for a scoped-key configuration that needs the keyed
  `IEncryptionKeyMigration<TContract>` alias. The remote host still controls authorization.
- Keep singleton local/remote compositions and their underlying stores in an account-owned
  provider. Keep a scoped repository out of a singleton composition. Use different local cache locations
  or the managed, partition-bound cache for separate accounts.

## What to share

| Component | Owner | Reason |
| --- | --- | --- |
| File reader, writer and pair | One built-in set per provider, contract and key | Repository operations and migrations use the same write gates and retention state. Register custom components before the repository. |
| File, memory, SegmentCore and Atlas repositories | Existing database registration | A store owns its indexes, caches and durable resources. A second resolution should reuse the store. |
| Default resilient synchronization checkpoint store | One per provider and composition | Two providers built from one service collection start independently. Supplying an explicit instance shares it deliberately. |
| Interface metadata and strict revision comparison | Shared for the closed contract type | Immutable metadata and a stateless comparison rule can be reused. Revision clocks and pending edits have separate owners. |
| Network grouping and host selection | Singleton with default immutable settings | Match coordinator, handover, dynamic routes and match state stay scoped. Supply per-match settings before registering networking to keep its policies scoped. |
| Studio, relationship grants and authenticated TCP state | Authorized scope or dedicated provider | A login change requires new authority, routes, subscriptions and caches. |
| TCP record storage helper | One reusable entry per server endpoint using a fixed serializer | Reuse requires the same effective payload limit. An active lease retains its own limit. The host resolves partition-specific keys per lease. |
| TCP snapshot and projected edit state | One operation | Pending fields, proof validation and revision checks belong to the current lease. |
| Record envelopes, query results, buffers and cancellation | One record, operation or explicitly bounded owner | Sharing this mutable data could mix edits, query state or caller cancellation. |

## Where construction belongs

Use DI for services and factories. Where a runtime parameter determines the lifetime, the
factory creates and hands off the owned resource. It avoids a service lookup per record and
allows an in-flight write to finish as the container shuts down. The File migration reader
can inspect the authenticated binary header with the same parser as ordinary revision reads
without constructing a serializer for every record.

In the hosted TCP path, a stateless factory supplies repository-owned session and operation
services. The lease still owns the mutable query state. The login owner may reuse an opaque
envelope codec only with the same serializer and effective size limit. Projected clients skip
that codec. Services injected by the application should be disposed by their owners.

The [managed local/remote factory](../src/InterfaceDB.Transport.Repositories/Repositories/LocalRemoteRepositoryFactory.cs)
builds a provider when it opens an approved cache generation. That provider owns a specific
location, contract version and encryption configuration. Reusing it globally would keep
the previous context after a version or account change. The [Studio endpoint](../src/InterfaceDB.Studio.Transport/StudioTcpEndpoint.cs)
creates an authorization scope for its work. Both are deliberate lifetime boundaries.

The public direct constructors and composition roots remain available. The transport still
constructs a short-lived snapshot repository and its index manager inside the operation
factory because they reference a live lease. The server binds its storage factory when
registering an endpoint. No extra container resolution is required for each returned row.

## Evidence from the 23 December 2026 check

**The measured allocation decreased for all ten operations. This run did not demonstrate
a latency improvement.** Nine median times increased. Prefix search was essentially flat.
The observed ID lookup took 0.101 ms longer and allocated about 1,093 fewer bytes per call.
The measurements came from two short runs roughly 50 minutes apart. They cannot establish
a repeatable regression or attribute the timing differences to a specific change.

Both builds included the [protected TCP identity checks](tcp-record-identity-20261223.md).
The baseline was the working tree immediately before the service lifetime work. Each build
ran once on the same Windows machine with .NET 10.0.14 in Release, using SegmentCore, MessagePack,
projected records, server search, loopback TLS, one password login per connection and a shared
dataset. The client and server ran in the same process. Optional notifications, watchers,
maintenance, telemetry and encryption at rest were off in both runs. Each operation had three
warm-ups followed by 41 timed calls on 200 records. Both runs verified the initial and final
data, result contents, IDs, revisions and deltas. Each made two password requests in total and
zero during warm ID lookups.

The [runner](../StorageBenchmarks.Transactions/ProductionGate/TypedTcpComparison.cs) constructs
the client directly once before timing. The direct and DI paths use the same execution
factory. These timings cover the TCP path and exclude container setup. They do not quantify
the File, migration or networking changes. Bytes are mean managed allocations for the whole
process per operation. They include temporary client, server and test allocations. Garbage
collection counts were identical across builds.

| Operation | Rows | Median before, ms | Median after, ms | p95 before, ms | p95 after, ms | Bytes before | Bytes after |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| ID lookup | 1 | 0.552 | 0.653 | 0.733 | 0.788 | 29,365 | 28,272 |
| Storage key | 1 | 0.733 | 0.840 | 0.828 | 1.044 | 35,000 | 34,303 |
| Save existing | 1 | 1.719 | 1.808 | 4.860 | 4.947 | 71,734 | 70,941 |
| No changes | 0 | 0.527 | 0.586 | 0.661 | 0.760 | 27,688 | 27,088 |
| One changed key | 1 | 0.791 | 0.829 | 1.019 | 1.006 | 43,705 | 42,657 |
| Exact predicate | 1 | 8.107 | 8.800 | 11.675 | 12.369 | 1,039,319 | 1,038,833 |
| Range | 18 | 4.533 | 4.646 | 6.122 | 5.820 | 915,411 | 913,948 |
| Prefix | 100 | 4.494 | 4.476 | 5.780 | 5.669 | 1,008,662 | 1,008,203 |
| Suffix | 1 | 3.778 | 3.887 | 4.836 | 5.769 | 897,818 | 896,922 |
| Contains | 1 | 3.731 | 3.840 | 4.781 | 4.963 | 899,720 | 898,346 |

[Raw samples and transport build IDs](measurements/tcp-lifetimes-20261223.csv)

Both runs created 1,056 property indexes. [Projected host searches](../InterfaceDB.Transport/Search/TcpServerSearch.cs)
default to lease-local indexes because a projected view can depend on the caller.
[SearchPartition](../InterfaceDB.Transport/Search/SearchPartition.cs) therefore builds indexes
from the authorized view for each search. The [follow-up measurements](tcp-projected-search-measurements.md)
show the cost of the old build and the effect of selecting only the applicable query indexes.
Both measurements used lease-local projected data. A host that can guarantee stable plain
views can now [retain scalar indexes by authorized data partition](tcp-repository.md#server-side-search).
Response objects, edit state, proofs and permissions still belong to one operation.

## Verification

The initial source inventory covered 636 runtime and app C# files. The expanded scan covered
746 non-test C# files in total, including the new execution factory, analyzers, tools, samples,
experiments and benchmark harnesses. Roslyn identified creation expressions and registrations for review. The initial
runtime inventory contained 256 singleton, 20 scoped and 11 transient registration calls
by method name. These are source locations. Generic methods, aliases, service descriptors
and runtime configuration affect the actual number of instances.

The change-based selector chose 1,125 cases across ten affected suites. Two additional
override tests ran individually after they were added. All 1,127 cases passed without skips. The selection validator checked 152 area rules. The tests
cover account isolation, root resolution, logout, scoped routes, custom serializers, File
component and envelope identity, partition key rotation, size limits and independent
synchronization checkpoints. The full release and container suites were outside this check.

To reproduce the timing on a checked-out build, use a new output file in the task's
scratch directory for each build. Point TEMP and TMP at that directory for this process.

~~~powershell
dotnet run --project StorageBenchmarks.Transactions -c Release -- --typed-tcp-comparison --records=200 --iterations=41 --features=none --record-access --auth=password --server-search "--output=$env:TEMP/lifetimes.json"
~~~
