# InterfaceDB.Transport

> **Project direction.** This preview runs on managed .NET 10. We plan to move engine development to Rust.
> Long-term support for this C# repository is undecided. No retirement date has been set.
> See the [preview.23 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md).

[Choose index modes and factories](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/indexes.md) on the contract and host. See [server search](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/tcp-repository.md#server-side-search) for mixed indexed and unindexed filters, and [password login](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/native-account-authentication.md#optional-login-per-tls-connection) for optional reuse on a single TLS connection.

## Protected record compatibility

Preview.23 uses record protocol v2 for direct and synchronized record access.
Upgrade protected clients and hosts together. Existing opaque aliases keep their wire
format. The host verifies a signed ID and revision on every existing-record update
and delete. See [key lifetime and restarts](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/tcp-record-access.md#hosting-and-key-lifetime)
before deploying.

## Optional settings in preview.23

- For a typed repository with a login bound to one TLS connection, `UseInlineReads`
  can send a later ID lookup or first search page with the next lease request.
  `UseParallelSnapshotDecoding` independently enables bounded client work for
  eligible read-only results. Both options default to false. See the
  [repository guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/tcp-repository.md#inline-reads-on-an-authenticated-connection).
- For a new SegmentCore application store, the TCP host can select a durable
  mutation write-ahead log. Existing participant stores retain their original
  setting. See [transaction protocol selection](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/tcp-transport.md#choosing-the-segmentcore-transaction-protocol).
- Use `.WithServerSearch()` on a trusted host for supported indexed expressions.
  For existing edits, `BatchMutationReads` lets eligible records share a bounded
  read before the revision checks and commit. Hosts can retain search indexes in
  memory and optionally [save an encrypted checkpoint](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/local-search-indexes.md).

## Optional TCP record access

Use matching preview.23 packages to enable `WithRecordAccess` on both ends of a typed repository.
The host stores the full envelope and returns the ID, revision, identity proof and approved fields. Supply a
server write policy and a data access policy. See the [record access guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/tcp-record-access.md)
for the direct and synchronized configurations. The existing envelope protocol stays available.

Use typed host registrations for user, membership or shared datasets. Before enabling a separate key ring for each dataset, follow the [key migration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/scoped-encryption.md).

Use matching `1.0.0-preview.23` versions across InterfaceDB packages.

Opt in to TCP contract discovery per alias. See the [host and client setup](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/tcp-transport.md#optional-contract-descriptions).

## Preview.17: all modules under MIT

Atlas, repository composition, storage migration, conflict resolution and managed TCP
extensions are now MIT licensed too. Install only the modules you use, with matching versions.
See the [package map and upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.17/documentation/preview17-release-notes.md).

## Preview.16

Preview.16 fixes File read/delete races and adds validated file leases and provider-composition capabilities. Existing data formats, durability, conflict checks and normal application notifications remain intact. Update the public package set together and rebuild. See the [release and upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.17/documentation/preview16-release-notes.md).

## Preview.15

Preview.15 fixes encrypted-field updates and migrations, concrete reads, checkpoint publication, delete-policy enforcement and authentication admission. See the [upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.17/documentation/preview15-release-notes.md). Keep all referenced InterfaceDB packages on the same version. Adds server-owned remote revisions, explicit import authorization and context-bound field encryption. Isolation, committed reads and durability are preserved. Follow the staged field-encryption and coordinated TCP upgrade instructions before deployment.

## Preview.13: tenant and group policies

`IDataAccessPolicy` separates data authorization from TLS/JWT authentication and store permissions.
Select private-user, tenant/group, unrestricted or custom boundaries per server registration.
`[StorageAccessClaim("tenant_id")]` plus `ContractDataAccessPolicy<T>` enforces record ownership
before writes and automatically indexes declared criteria. Bounded partition indexes accelerate
scoped reads; cached keys never replace authorization. See the
[source integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/data-access-policies.md) for DI, serializers,
notifications, limits and breaking-change migration. These APIs replaced the preview.12 scoping configuration. Use matching preview.23 packages on clients and servers.

## Inherited preview.12 storage baseline

File and SegmentCore reads return independent committed copies, including strong/weak caches. Unsaved edits stay private until a successful save. Correctness fixes cover indexed predicates, key identity, index failure visibility, transactions and compaction-safe scans. Serializer-aware context handling removes unused work without changing encryption or durability defaults.

Cached selective searches improve, while copied large results and scans cost more. See the [preview.12 upgrade notes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.17/documentation/preview12-release-notes.md) and [measured trade-offs](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.17/documentation/performance-proposal-review-20261020.md). Update all InterfaceDB packages together and rebuild.

Optional MIT TLS TCP connector and host for InterfaceDB on .NET 10.

The client uses `TcpRepository<TContract>` (`IRepository<TContract>`) to access one remote
database. Database files stay on the host. `ITcpRecordReader<TContract>.GetByRecordIdAsync`
reads one physical ID. Keyed operations can reuse bounded key metadata under a fresh
authenticated lease. Enable `WithServerSearch` on a typed host registration to filter
eligible `SearchFirstAsync` and `SearchManyAsync` expressions near storage. Exact matches,
ordinal prefixes, suffixes, substring searches and ranges use the deployed contract indexes
when available. Compiled delegates and unsupported expressions keep client-side evaluation.
See [server-side search and fallback](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/tcp-repository.md#server-side-search).
Matching clients and hosts can reuse one idle TLS connection per typed repository.
Each operation authenticates again and releases its data lock when finished.
Set `TcpStoreClientOptions.ReuseRepositoryConnections` to `false` or
`TcpStoreHostOptions.MaximumIdleConnections` to `0` to use one connection per call.
The client creates no local database, queues no offline writes, and fails requests when disconnected.

Includes JWT-authenticated access, strict revisions, atomic batches, disposable account-scoped
pub/sub hints, explicit compatibility manifests, and a runnable SegmentCore host. The default
envelope serializer remains MessagePack; a configured revision-aware serializer can be shared
with storage. TCP control frames retain their MessagePack protocol.

Install `InterfaceDB.Transport` version `1.0.0-preview.23`. Keep all InterfaceDB package versions aligned.

```shell
dotnet add package InterfaceDB.Transport --version 1.0.0-preview.23
```

See the [online TCP guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/tcp-repository.md),
[hosting guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/tcp-transport.md),
and [typed client sample](https://github.com/ToolMaker/InterfaceDB/tree/v1.0.0-preview.17/samples/InterfaceDB.TcpRepository.Client).

Configure TLS, JWT issuer/audience and application authorization before exposure. One process
owns each physical database. A lost write acknowledgement requires reconciliation before retry.

## MIT and voluntary support

All implemented InterfaceDB modules are now open source under MIT.
If InterfaceDB is useful to you, please consider [sponsoring maintenance](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md).
Sponsorship is optional and adds no license or feature conditions.
See the [preview.23 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md).
