<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.Transport

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

**Preview.25**

Use matching hosts and clients for indexed queries, paging and write acknowledgements. Flush remains the safe default. Review both endpoint policies.

The package combines client and server code. Section 1A lists the client sources available separately under MIT.

Host a database over TLS or connect to it through an InterfaceDB repository. Supports scoped access, server-side indexed searches, change subscriptions and revision checks.

[Choose a connection](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/connect.md) · [Set up authentication](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/security.md) · [Isolate accounts](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/scope.md)

```powershell
dotnet add package InterfaceDB.Transport --version 1.0.0-preview.25
```

## Online access

The client uses `TcpRepository<TContract>` (`IRepository<TContract>`) to access one remote
database. Database files stay on the host. `ITcpRecordReader<TContract>.GetByRecordIdAsync`
reads one physical ID. Keyed operations can reuse bounded key metadata under a fresh
authenticated lease. Enable `WithServerSearch` on a typed host registration to filter
eligible `SearchFirstAsync` and `SearchManyAsync` expressions near storage. Exact matches,
ordinal prefixes, suffixes, substring searches and ranges use the deployed contract indexes
when available. Compiled delegates and unsupported expressions keep client-side evaluation.
See [server-side search and fallback](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/tcp-repository.md#server-side-search).
Matching clients and hosts can reuse one idle TLS connection per typed repository.

A new operation obtains its own authorized lease. With [connection login](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/native-account-authentication.md#optional-login-per-tls-connection), both peers must opt in. The host checks account state, expiry and access on each operation.

Set `TcpStoreClientOptions.ReuseRepositoryConnections` to `false` or
`TcpStoreHostOptions.MaximumIdleConnections` to `0` to use one connection per call.
The client creates no local database, queues no offline writes, and fails requests when disconnected.

Includes JWT-authenticated access, strict revisions, atomic batches, disposable account-scoped
pub/sub hints, explicit compatibility manifests, and a runnable SegmentCore host. The default
envelope serializer remains MessagePack; a configured revision-aware serializer can be shared
with storage. TCP control frames retain their MessagePack protocol.

## Protected record compatibility

Upgrade clients and hosts together. All TCP connections require IDBT 4. Typed clients also require TLS ALPN `idb-lease/7`.
Check the [backing store](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/current-runtime.md#segmentcore-upgrade-checks) before updating the host. Default SegmentCore stores from preview.20 and preview.23 cannot be opened by this runtime.
See the [required formats](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/current-runtime.md) and [ordered reads and tracing](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/record-batches-and-tcp-tracing.md).
Protected records use protocol v2 for direct and synchronized record access. The host verifies a signed ID and revision on every existing-record update
and delete. See [key lifetime and restarts](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/tcp-record-access.md#hosting-and-key-lifetime)
before deploying.

## Optional settings in preview.25

- For a typed repository with a login bound to one TLS connection, `UseInlineReads`
  can send a later ID lookup or first search page with the next lease request.
  `UseParallelSnapshotDecoding` independently enables bounded client work for
  eligible read-only results. Both options default to false. See the
  [repository guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/tcp-repository.md#inline-reads-on-an-authenticated-connection).
- For a new SegmentCore application store, the TCP host can select a durable
  mutation write-ahead log. Existing participant stores retain their original
  setting. See [transaction protocol selection](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/tcp-transport.md#choosing-the-segmentcore-transaction-protocol).
- Use `.WithServerSearch()` on a trusted host for supported indexed expressions.
  For existing edits, `BatchMutationReads` lets eligible records share a bounded
  read before the revision checks and commit. Hosts can retain search indexes in
  memory and optionally [save an encrypted checkpoint](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/local-search-indexes.md).

## Optional TCP record access

Use matching preview.25 packages to enable `WithRecordAccess` on both ends of a typed repository.
The host stores the full envelope and returns the ID, revision, identity proof and approved fields. Supply a
server write policy and a data access policy. See the [record access guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/tcp-record-access.md)
for the direct and synchronized configurations. The existing envelope protocol stays available.

Use typed host registrations for user, membership or shared datasets. Before enabling a separate key ring for each dataset, follow the [key migration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/scoped-encryption.md).

Use matching `1.0.0-preview.25` versions across InterfaceDB packages.

Opt in to TCP contract discovery per alias. See the [host and client setup](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/tcp-transport.md#optional-contract-descriptions).

## Tenant and group policies

`IDataAccessPolicy` separates data authorization from TLS/JWT authentication and store permissions.
Select private-user, tenant/group, unrestricted or custom boundaries per server registration.
`[StorageAccessClaim("tenant_id")]` plus `ContractDataAccessPolicy<T>` enforces record ownership
before writes and automatically indexes declared criteria. Bounded partition indexes accelerate
scoped reads; cached keys never replace authorization. See the
[source integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/data-access-policies.md) for DI, serializers,
notifications, limits and breaking-change migration. These APIs replaced the preview.12 scoping configuration. Use matching preview.25 packages on clients and servers.

## Host configuration

See the [online TCP guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/tcp-repository.md),
[hosting guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/tcp-transport.md),
and [typed client sample](https://github.com/ToolMaker/InterfaceDB/tree/v1.0.0-preview.25/samples/InterfaceDB.TcpRepository.Client).

Configure TLS, authentication and application authorization before exposure. One process owns each physical database. Reconcile a lost write acknowledgement before retrying.

## Versions and support

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/README.md)

InterfaceDB runs on managed .NET 10.

[Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
