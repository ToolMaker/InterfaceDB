# InterfaceDB 1.0.0-preview.23

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.23) · [Package guide](engine-modules.md#what-to-install) · [18-package inventory](../Scripts/PackageProjects.json) · [Publication and verification](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview23-validation.md) · [Index guide](indexes.md)

**Upgrade protected TCP clients and hosts together.** This release changes the protected record protocol and restricts identity setters. Existing preview.22 data files need no format conversion for these changes. Rebuild applications and custom providers. No new storage engine or account provider is required.

## Upgrade from preview.22

1. Back up your complete stores and key material. Allow pending offline changes to synchronize before upgrading protected record connections. Record the current transaction protocol and source dataset identity. Test an application restore.
2. Update every InterfaceDB package used by the client, host and extensions to `1.0.0-preview.23`. Keep the application on .NET 10. Restore, rebuild and redeploy all consumers. The managed core still uses RadixForge 1.2.0.
3. If code assigns keys or revisions, follow the [identity changes](#read-only-record-identity) below. Verify a read, edit, stale save and delete using a test store.
4. If you use `WithRecordAccess`, upgrade both peers in one maintenance window. Protected v1 and v2 reject each other with `IncompatibleManifest`. Reconnect to refresh signed setups and reload protected records. Keep the same authentication authority, scope mapping and record projection. Opaque connections use the existing record format and negotiate optional capabilities.
5. Leave existing storage transaction settings in place. Use the settings below only after testing representative data and recovery. On rollback, deploy matching client and host versions together. Reconcile uncertain writes before retrying. Keep backups of the database and its keys separate from derived indexes.

```powershell
dotnet add package InterfaceDB --version 1.0.0-preview.23
# Only if the application uses these providers
dotnet add package InterfaceDB.Storage.SegmentCore --version 1.0.0-preview.23
dotnet add package InterfaceDB.Transport --version 1.0.0-preview.23
```

### Package README clarification

Use `1.0.0-preview.23` for every InterfaceDB package you reference. Older paragraphs in the published SegmentCore, Authentication and Transport READMEs still mention preview.15, and some older guide links point to preview.17. Those references describe earlier releases. For this release use the [SegmentCore registration](segment-core-storage-provider.md#install-and-register), [authentication](native-account-authentication.md), [data access](data-access-policies.md) and [TCP setup](tcp-repository.md) guides. The package dependencies and install commands specify preview.23.

### Read-only record identity

`IEnvelopeIdentity` exposes `RecordId` and `Revision` on the existing envelope and transport reference. The revision identifies the saved state of one record. `VersionTag` identifies the contract schema. Continue editing the object returned by the repository and use the result of each save.

A comparison against the preview.22 package APIs identified six intentional setter changes.

| Type | Affected members | How to upgrade |
| --- | --- | --- |
| `IObjectEnvelope<TContract>` | `EnvelopeCacheKey` and `RevisionTimestampUtcMicroseconds` | Applications can read both. Provider infrastructure owns assignment. Follow the [custom identity factory example](envelope-revisions.md#using-the-read-only-identity). |
| `FileObjectEnvelope<TContract>` | The same two members | The concrete implementation accepts initial values during construction. Remove subsequent assignments. Use the supported import path to preserve existing revisions. |
| `TcpRecordReference` | `RecordId` and `Revision` | Use the positional constructor for a reference. Creating one does not create a valid proof for a protected write. |

Ordinary application code should leave a new object's envelope unset. Keep the envelope when editing a loaded object. Direct calls compiled against the old setters can fail at runtime.

### Protected TCP record protocol v2

For an update or delete, the host verifies a proof tied to the authenticated identity, dataset, contract, projection, record ID and revision. A stale revision still conflicts. Each protected record carries 32 additional proof bytes, so recheck frame, page and batch limits.

A host-generated signing key lasts for that host instance. If an edit must remain valid across a restart, provide a dedicated 32-byte secret through `TcpStoreHostOptions.RecordIdentitySigningKey`, distinct for each logical database. Otherwise reload after restart or rotation. Keep the secret on the host, separate from encryption and authentication keys. See [record access and rollout](tcp-record-access.md) and the [identity measurements](tcp-record-identity-20261223.md).

## Search and indexes

- [Choose index modes](indexes.md) for equality, range, prefix, suffix or substring searches. Inspect `ExplainSearch` locally. Control lookup algorithms and in-memory index repositories separately through keyed DI. No per-user result cache is required.
- [Server-side search](tcp-repository.md#server-side-search) is enabled per host alias. The client prefers it when supported. The host can narrow approved indexed fields and return eligible objects. The client validates the original expression. Some predicates still require an authorized snapshot.
- Reuse [stable projected indexes](tcp-projected-index-reuse.md) only when the approved values are identical for all authorized readers of the partition and the change feed covers every change. Caller-dependent projections should keep the default temporary index.
- [Local index storage](local-search-indexes.md) is optional on TCP. Use in-memory indexes alone or add an encrypted, rebuildable checkpoint. Embedded SegmentCore and Atlas have separate catalog settings and an optional write-behind interval. Record commits, public notifications and catalog persistence remain independent.

## Windows recovery

SegmentCore now tolerates brief Windows sharing violations when activating a recovered segment under the writer lease. This only retries opening the existing file. A persistent block or a change detected during the wait still fails safely. See [Windows restart behavior](segment-core-storage-provider.md#windows-restart-after-a-process-exit).

## Network, writes and memory

| Goal | Setting and trade-off |
| --- | --- |
| Reduce handshakes | A typed repository can reuse one negotiated idle TLS transport by default. Each operation still needs an authorized lease. There is no shared cross-account connection pool. Check host idle capacity and relay limits. |
| Reuse a password login | Opt in on the host and client with `AllowConnectionLogin` and `UseConnectionLogin`. A login belongs to one physical connection. Account state, expiry, permissions and scope are checked again. JWT behavior remains separate. [Connection login](native-account-authentication.md#optional-login-per-tls-connection) |
| Combine network work | `UseDiscoveryLogin` and `UseInlineReads` are opt-in capabilities. `BatchMutationReads` groups eligible small existing records before revision checks. `UseBatchCommitCursors` can avoid reading back an acknowledged batch. [Negotiation and limits](tcp-repository.md) |
| Decode larger reads | Opt into `UseParallelSnapshotDecoding` for eligible results. `UseSnapshotReadAhead` also requires parallel decoding. Measure peak memory and latency. |
| Try a different durable commit path | New SegmentCore TCP application stores can select [mutation WAL](tcp-transport.md#choosing-the-segmentcore-transaction-protocol). The default remains participant commit. Plan for journal space, checkpoints and recovery. |
| Reduce local cache work | [Memory repositories](memory-repository.md) can opt into `ReuseScalarSnapshots` on eligible implementations. `MaximumDeliveryBatchSize` defaults to one and can group writes to a compatible backing store. A memory acknowledgement alone is volatile. |

The [network comparison](tcp-comparison-20261224.md) measures complete objects and includes slower results. The [cache comparison](memory-cache-comparison-20261223.md) separates in-process and network paths. Treat these as workload measurements, not deployment guarantees.

## Development and support

Use [affected tests](../CONTRIBUTING.md#local-verification) for everyday development. CI uses unfiltered standard suites. NuGet publication also requires the container suites, including Keycloak. See [release checks](releasing.md).

All packages remain MIT licensed. This release runs on managed .NET 10. The [planned Rust work](engine-modules.md) has no release date. Long-term support for this C# repository remains undecided. Device qualification, physical power-loss tests and other [stable release gates](roadmaps.md) are separate from preview publication.
