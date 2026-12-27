# InterfaceDB 1.0.0-preview.24

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.24) · [Package guide](engine-modules.md#what-to-install) · [18-package inventory](../Scripts/PackageProjects.json) · [Release checks](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview24-validation.md)

**Upgrade all TCP clients and hosts together.** Preview.24 requires IDBT 4,
uses a new typed lease protocol and removes earlier readers, configuration switches and conversion
tools. File, Memory, SegmentCore and Atlas remain available. The 18 package IDs
and the .NET 10 target stay the same.

**Existing SegmentCore database?** The default stores created in preview.20
and preview.23 did **not** open in the upgrade checks. The same limit applies
to the TCP host's backing store. Keep the original environment until you have
verified the [engine and stripe requirements](current-runtime.md#segmentcore-upgrade-checks)
on a copy. A fresh development environment needs a separate, empty storage root.

## Upgrade from preview.23

1. Synchronize pending edits on each device. Finish outstanding migrations and
   stop writes. Retain the matching application, complete stores, keys, signing
   material, independent witnesses and receipts. Verify a restore on a copy.
2. Check the [required formats and API changes](current-runtime.md). Existing
   stores must already meet those requirements. An older reader or conversion
   tool is unavailable in this release. If a store is unsupported, keep its
   original installation intact. Never delete a clock, manifest or receipt to
   force the database to open.
3. Pin every InterfaceDB package you use to `1.0.0-preview.24`. Rebuild clients,
   providers, hosts and plugins. For example, an application using local File
   storage and a remote repository can install the following packages.

   ```sh
   dotnet add package InterfaceDB --version 1.0.0-preview.24
   dotnet add package InterfaceDB.Transport --version 1.0.0-preview.24
   ```

4. Use `IStoredContract<T>` directly in place of `IRepoDto<T>`. Register peer
   networking with `AddInterfaceDbP2PNetworking()`. For managed storage use
   [LocalRemoteRepositoryFactory](server-managed-setups.md) with server-selected
   settings or an injected local provider. Custom serializers that participate in
   application schema migration need [IContractMigrationCodec](migrations.md#serializer-capability).
5. Test the upgraded application with isolated store copies. Check record counts,
   revisions, searches, encrypted values, saves, stale-write rejection and reopen.
   Deploy TCP peers together. Test subscriptions, data isolation and reconnect
   with separate accounts. Reconcile any later writes before restoring backups.

### TCP compatibility

Typed repositories require TLS ALPN `idb-lease/7`, including when they carry
opaque envelopes. The previous preview cannot negotiate this lease. A mismatch
can fail during TLS setup before login. Check both deployed versions first.
Keep TLS validation enabled. The [transport guide](tcp-transport.md#protocol-and-resource-bounds)
describes raw and subscription frames. In loopback tests, a raw ping and
an authenticated typed save and read worked with preview.24 on both ends.
Pairing preview.24 with preview.20 or preview.23 failed in both directions.
[Protected records](tcp-record-access.md)
still use record protocol v2 and require matching signing configuration.

### Storage compatibility

Use typed `IDB6` for built-in MessagePack storage and context-bound `IDBE` v3
for encrypted records and fields. Protobuf retains its own envelope. Committed
records require positive revisions. Preserve SegmentCore's existing router,
stripe layout and transaction protocol. Check engine 1.1, explicit v2 stripe
metadata and the v2 primary checkpoint. Provider transfer receipts must use
format 3. Review [all format requirements](current-runtime.md#required-formats)
before opening existing data. Application contract migrations remain separate.

## What changed

- **Read a list of records in order.** Inject `IRecordBatchReader<T>` and pass up to
  1,024 physical IDs to `GetByRecordIdsAsync`. A missing ID gets a null slot.
  Duplicate slots share one result within the call. A local batch follows the
  provider's visibility rules. [Examples and limits](record-batches-and-tcp-tracing.md).
- **Coordinate TCP operations.** Eligible shared journals can opt in to
  [concurrent replacements of distinct existing records](tcp-transport.md#concurrent-update-leases).
  The default remains one writer per scope. Partitioned and projected stores keep
  their usual controls. Providers can offer [committed read views](tcp-transport.md#committed-read-views).
  The host retains coordinated admission when that capability is unavailable.
- **Trace storage and transport separately.** Opt-in [phase events](record-batches-and-tcp-tracing.md)
  separate admission, reads, updates, storage writes and durability barriers.
  [Read execution policies](read-execution-policy.md) control eligible parallel work.
  Earlier benchmark reports describe the builds they measured.
- **Preserve damaged Atlas records.** A complete record that fails verification
  stops recovery and stays on disk for investigation. A clearly incomplete final
  write can still be trimmed. Keep a verified backup before repair.
- **Publish an admitted subset during provider transfer.** An optional
  [migration admission policy](storage-migration-admission.md) can defer valid
  current-format records and allow reads and writes on those already admitted.
  The default waits for the whole transfer. Missing sources, corruption and
  unsupported formats still stop migration.

## Studio from source

[Studio](studio.md#enable-layers-per-registration) prepares approved report
fields once per named registration. Access is checked on every request.
Rebuild the Studio host from source. The database packages do not include the viewer.
