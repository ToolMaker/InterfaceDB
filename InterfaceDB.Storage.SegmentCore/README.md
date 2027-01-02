<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.Storage.SegmentCore

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

**Preview.25**

Choose when a single write is acknowledged. The default waits for flush. Keep engine 1.1 and the required stripe metadata. Test recovery on a copy.

Persist records for an InterfaceDB contract in an append-only log with atomic batches, checkpoints, compaction, backup and recovery. Use the same typed repository as File storage.

[Compare storage providers](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/storage.md) · [SegmentCore guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/segment-core-storage-provider.md)

**Upgrade warning.** Older default SegmentCore stores created with preview.20
and preview.23 cannot open with this package. Preview.25 requires engine 1.1
and v2 stripe metadata, including for the TCP host. Keep existing stores on their
original runtime until you have tested an isolated copy. See the
[upgrade checks](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/current-runtime.md#segmentcore-upgrade-checks).

## Install and register

```powershell
dotnet add package InterfaceDB.Storage.SegmentCore --version 1.0.0-preview.25
dotnet add package Microsoft.Extensions.DependencyInjection --version 10.0.16
```

Use `InterfaceDB.Storage.SegmentCore` and `InterfaceDB` at `1.0.0-preview.25` together. Configure your contract, data root and storage policy, then register with `AddSegmentCoreRepository<TContract>`. Follow the [complete registration example](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/segment-core-storage-provider.md#install-and-register) and [getting-started guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/getting-started.md).

## Indexes and recovery

[Property indexes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/indexes.md) run in memory. Eligible embedded stores can restore a local catalog and coalesce background checkpoints. For memory-only indexing, disable `UsePersistentSearchIndexCatalog` and leave `SearchIndexWriteBehindInterval` null. [TCP index storage](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/local-search-indexes.md) has separate options.

Includes stricter backup and restore checks, optional record rollback protection and key migration. See [security maintenance](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/security-maintenance.md).

## Choosing maintenance behavior

Default compaction is `SlicedAppend`. `IndependentOutput` is an explicit option: selected records are copied to immutable cleanup files while ordinary writers use their existing logs. Publication rechecks physical identity so a stale copy cannot replace a newer save/delete/recreation. Active readers and retained editing baselines remain protected.

The following is a provider-options fragment; supply it to your existing `AddSegmentCoreRepository<T>` registration:

```csharp
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Repositories.Adapters.Embedded;

var providerOptions = new SegmentCoreRepositoryOptions
{
    CompactionOptions = new()
    {
        Mode = SegmentCoreCompactionMode.IndependentOutput,
        MaximumCopyConcurrency = 2,
        Selection = new()
        {
            MaximumCandidates = 8,
            MaximumCopyBytes = 64L * 1024 * 1024
        }
    }
};
```

**Verify a backup before deployment.** Both compaction modes require engine format **1.1**. Selecting `SlicedAppend` or independent-file compaction leaves the format unchanged. Stores with a different format must remain with their matching software.

Both compaction modes require the mutation-WAL protocol. The repository provider selects it for you. Raw-store callers must select it explicitly. A null schedule uses automatic scheduling. Configuring a policy does not start another worker. `EnableBackgroundMaintenance = false` leaves polling to the application.

`ICompactionMaintenance<T>` exposes advisory estimates and manual execution. Policies can use explicit activity/window hints; budgets can be shared between stores on the same volume. Manual work still obeys retention, reader and free-space safety. Checkpoint/publication/retirement pauses remain, and some metadata I/O is outside the copy-byte budget.

Maintenance summaries report physical work rather than logical entity changes. Moving a record does not advance its revision or emit Created/Changed/Deleted. Reclaimed bytes mean observed net reduction, not simply all deleted-file bytes; concurrent growth and retained history affect the result. Failed retirement is observable and may leave a partial cleanup. [Full maintenance configuration and recovery rules](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/compaction-maintenance.md).

## Durability, performance and ownership

Ordinary single saves/deletes use the owning stripe's atomic append and still wait for the configured durability policy. `SaveManyAsync` and explicit transactions retain coordinated atomic commit, including batches containing one item. Single-write transaction counters therefore differ from explicit-transaction counters.

Recovery reuses validated stripe results while keeping exclusive ownership. Bulk reads and scans reduce allocations and repeated metadata work while preserving checksums, complete-object materialization and guarded cache publication. These are workload-dependent improvements, not a universal SQLite ranking or a guarantee of zero GC/maintenance latency. [Fast-path details](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/storage-fast-paths.md).

One owning process is allowed per live store root. Transactions cover one contract store, not multiple stores or machines. Notifications are local observations through one repository owner, not a durable feed. Retained edit handles expire and do not survive close/restart; backups cover current/recovery state, not resumable editing sessions.

## Restore admission

The existing `RestoreBackupAsync(backup, destination, storeOptions, cancellationToken)` overload uses the new defaults. Use the overload with `SegmentCoreRestoreOptions` to set deployment-specific limits:

```csharp
var restored = await SegmentCoreStore.RestoreBackupAsync(
    backupDirectory,
    destinationDirectory,
    storeOptions,
    new SegmentCoreRestoreOptions
    {
        MaximumFiles = 25_000,
        MaximumTotalBytes = 128L * 1024 * 1024 * 1024,
        MaximumDuration = TimeSpan.FromHours(2),
        MinimumFreeSpaceReserveBytes = 512L * 1024 * 1024
    },
    cancellationToken);
```

Defaults are a 16 MiB manifest, 100,000 files, 1 TiB total, 256 GiB per file, four path components, 24 hours, required free-space admission, and a 64 MiB reserve. Validation and SHA-256 checks complete before the new destination is published. Protect or sign the manifest separately when backup authenticity is required.

## Preview.25 requirements

Preview.25 requires engine 1.1, explicit version 2 stripe metadata,
current component formats and unchanged routing. Keep the full pre-upgrade backup,
its keys and matching application. Check an isolated copy. A populated store with
missing or unsupported metadata cannot be adopted or upgraded by this provider.

Use a matching serializer and an explicit `StoredRuntimeTypeAllowlist<TContract>`
for implementations outside the contract assembly. Built-in MessagePack uses
`IDB6`. AES-GCM stores and fields require their matching `IDBE` v3 contexts.
To rotate current keys, configure `ReencryptOnRead`, enumerate every record,
checkpoint, run `VerifyIntegrityAsync` and verify on reopen.

## Further reading

- [Complete provider guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/segment-core-storage-provider.md)
- [Revision and metadata operations](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/envelope-revisions.md)
- [Retained editing and strategy examples](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/retained-editing.md)
- [Notification semantics and limits](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/repository-notifications.md)

## Versions and support

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/README.md)

InterfaceDB runs on managed .NET 10.

[Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
