<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Deploying InterfaceDB 1.0.0-preview.24

This is the preview.24 baseline. For the next release, follow the [preview.25 upgrade checklist](preview25-release-notes.md) as well.

**Breaking changes from preview.23.** Match the [package versions](engine-modules.md#what-to-install)
and plan a coordinated update for TCP hosts and clients. The [upgrade guide](preview24-release-notes.md)
covers application changes. Check existing data against the table below before switching.

**File, SegmentCore and Atlas remain available.** Their repository registrations,
normal operations, application schema migrations and current-key rotation remain.
The removed adapters belonged to the retired offline old-data converter. This
build cannot convert unsupported records and has no in-place downgrade path.

## Before switching

1. Stop new writes. Finish retained edits, synchronize every device, drain queued
   changes and finish any handover with the software that created it. Check
   pending counts on each client. A cache with pending mutations may hold the
   only copy of an edit.
2. Keep a verified backup of each complete store, the matching applications,
   key material, independently trusted witnesses, metadata and migration receipts.
   Test a recovery on an isolated copy. Never delete a manifest, clock, witness,
   pending queue or receipt to get a store to open.
3. Rebuild clients, hosts, plugins and custom providers against one source revision.
   Choose a fresh store for a new deployment. For an existing database use an isolated
   copy first. Match the formats below, then check counts, representative values,
   keys, positive revisions, encryption, indexes, change feeds and recovery after restart.
   Opening a store alone does not validate every lazily loaded record.
4. If a required format does not match, keep the original environment intact.
   Do not switch that installation. There is no automatic conversion, fallback
   reader or replacement import command in this build.
5. Switch all clients and hosts together, including raw and subscription clients.
   Confirm authentication, tenant isolation, read/write access and subscriptions
   with distinct accounts. Reconnect and verify that pending work is empty.
   Before rolling back, reconcile writes made after the backup.

## Required formats

| Boundary | Requirement |
| --- | --- |
| TCP | `IDBT` version 4 with an 18-field MessagePack frame. Typed leases use TLS ALPN `idb-lease/7`. Search, login, keyed reads, cursors, concurrent updates and committed read views are optional. Rebuild both peers for the new read feature bit. Raw connections and subscriptions use the current frame. |
| Protected records | Use matching `IDB-record-v2:` manifests and signing configuration. Cache identity includes this format. Verify access again before reusing a device cache. |
| Versioned host | An existing versioned root needs its active pointer and manifest. A new root must be empty. No implicit adoption of another directory. |
| MessagePack | Typed `IDB6` with an enrolled implementation. Standalone Protobuf remains a separate serializer with its own envelope format. |
| Encrypted storage | Context-bound `IDBE` version 3 for encrypted records and fields. Preserve the original repository identity, key and declared field name. Standalone encryption uses its own domain. No plaintext admission or unbound ciphertext switch. |
| Revision | A committed typed record needs a positive revision. Zero remains available to represent an unsaved candidate or an insert precondition. |
| SegmentCore | Engine 1.1 with matching component versions, primary checkpoint v2 and explicit stripe manifest v2 for all routers. Preserve the router, seed, stripe count and transaction protocol. Both compaction strategies use this format. |
| Provider transfer | Receipt format 3. Pending and published keys govern what can be imported. An earlier receipt cannot authorize a restart or cleanup in this build. |
| Resilient repository | Synchronization metadata v3. The record envelope owns the revision. Device state is account-specific. |
| Peer history | Assigned records require their original creation sequence, including after an edit. Unassigned mutations receive a sequence at the relay. Missing history metadata cannot be inferred from the latest edit. |

A mixed-version TCP deployment may report a TLS `AuthenticationException` before
login because the peers have no common application protocol. Check the deployed
builds and the certificate diagnostics. Do not disable TLS checks or retry writes
whose outcome is unknown. See [TCP transport](tcp-transport.md) and
[protected record access](tcp-record-access.md).

## SegmentCore upgrade checks

Tests with signed preview.20 and preview.23 packages identified two independent
requirements. The store's engine must be 1.1 and the stripe manifest must be v2.
An earlier engine or stripe layout is sufficient to prevent opening the store.
This also applies when the database sits behind a TCP host.

| Engine on disk | Stripe manifest | Result in the upgrade fixtures |
| --- | --- | --- |
| 1.0 | v1 | Refused. This was the earlier default. |
| 1.0 | v2 | Refused at the engine version check. |
| 1.1 | v1 | Refused at stripe validation. This can report an object log corruption error. |
| 1.1 | v2 | Opened, updated and reopened with the same router and transaction settings. |

The older runtime could still reopen the refused fixtures. Their files were
unchanged after the attempt. These results cover the tested layouts and do
not establish that any particular database is safe to open. Other format,
authorization, key, integrity and identity checks still apply.

Use a verified copy to rehearse the upgrade. Keep unsupported installations
on their original runtime. Never change a manifest by hand, change the router
for an existing store or remove files to bypass validation. To try preview.24
with new data, choose a separate empty directory on each host and client.

## Application changes

- Implement `IStoredContract<T>` directly. The earlier `IRepoDto<T>` alias
  has been removed. For peer routing use `AddInterfaceDbP2PNetworking()`.
- Remove `LocalStorageChangeSuppression` and the path-only `AcknowledgeLocalChange`
  hook. Neither suppressed duplicates. File change subscribers must remain idempotent.
- Use `AddFileRepository<T>`, `AddSegmentCoreRepository<T>` or `AddAtlasCoreRepository<T>`
  at the composition root. Inject `IRepository<T>` into consumers. For a customized
  file layout use `IEnvelopeStorageIdentityFactory<T>`. The flat implementation is
  `FlatFileNameFactory<T>`.
- For signed, server-selected client settings use `LocalRemoteRepositoryFactory.CreateFromServer`.
  For application-selected settings pass an `IManagedLocalRepositoryProvider<T>` to
  `LocalRemoteRepositoryFactory.CreateWithTcp`. See the [provider table](server-managed-setups.md)
  and [example composition](../samples/InterfaceDB.LocalRemote.Client/ExampleComposition.cs).
- For a provider-owned clock, inject
  `Idb.Libraries.Abstractions.Services.Serialization.IRevisionTimestampGenerator`.
  The duplicate interface and clock adapter in `Idb.Commercial.Repositories` have
  been removed. Follow the [revision allocation rules](envelope-revisions.md#provider-owned-revision-clocks).
- Remove `EncryptedFieldWrites`, `AlgorithmVersion`, `AllowUnencryptedPayloads`,
  `AllowContextlessPayloadMigration` and `LegacyKeyId` from old configurations. The current
  encryption format requires context. Retain the keys and deployment identity
  required by each protected store. Key rotation still applies to supported records.
- Configure serializer bounds and runtime types explicitly. A custom serializer that
  handles [application version changes](migrations.md#serializer-capability) must implement
  `IContractMigrationCodec`. Ordinary storage does not require a migration codec.
- Use [provider transfer](storage-migration.md) to move supported data between
  providers. [Partial availability](storage-migration-admission.md) uses an optional
  admission policy, preserves committed revisions and allows edits to published records.
- Rebuild code that calls `SegmentCoreEncodedEnvelopeStore.OpenAsync` or
  `VersionedTcpStore.OpenAsync`. Review positional arguments, especially
  limits, partition indexes, cancellation and transaction settings.
- Rebuild custom lifecycle, serializer and migration extensions. Use
  `BinaryObjectSerializer<T>` with a payload limit and runtime type allowlist.
  Move codec-specific migrations to `IContractMigrationCodec`. The old
  serializer option properties on `FileSystemMigrationStrategyBase<T>`
  and the zero-revision repair settings have been removed.
- Keep [current key maintenance](security-maintenance.md) and [application schema changes](migrations.md)
  separate from engine and wire formats. Changing a C# interface version cannot make a
  retired storage format readable.
