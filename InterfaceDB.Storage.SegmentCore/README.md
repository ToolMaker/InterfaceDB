# InterfaceDB.Storage.SegmentCore

Persist records for an InterfaceDB contract in an append-only log with atomic batches, checkpoints, compaction, backup and recovery. Use the same typed repository as File storage.

[Compare storage providers](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/guide/storage.md) · [SegmentCore guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/segment-core-storage-provider.md)

## Install and register

```powershell
dotnet add package InterfaceDB.Storage.SegmentCore --version 1.0.0-preview.23
dotnet add package Microsoft.Extensions.DependencyInjection --version 10.0.12
```

Use `InterfaceDB.Storage.SegmentCore` and `InterfaceDB` at `1.0.0-preview.23` together. Configure your contract, data root and storage policy, then register with `AddSegmentCoreRepository<TContract>`. Follow the [complete registration example](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/segment-core-storage-provider.md#install-and-register) and [getting-started guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/getting-started.md).

## Indexes and recovery

[Property indexes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/indexes.md) run in memory. Eligible embedded stores can restore a local catalog and coalesce background checkpoints. For memory-only indexing, disable `UsePersistentSearchIndexCatalog` and leave `SearchIndexWriteBehindInterval` null. [TCP index storage](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/local-search-indexes.md) has separate options.

Includes stricter backup and restore checks, optional record rollback protection and key migration. See [security maintenance](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/security-maintenance.md).

## Choosing maintenance behavior

Default compaction is `SlicedAppend`. `IndependentOutput` is an explicit option: selected records are copied to immutable cleanup files while ordinary writers use their existing logs. Publication rechecks physical identity so a stale copy cannot replace a newer save/delete/recreation. Active readers and retained editing baselines remain protected.

The following is a provider-options fragment; supply it to your existing `AddSegmentCoreRepository<T>` registration:

```csharp
using Idb.Storage.SegmentCore;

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

**Back up before using this option.** Its first execution upgrades the durable engine manifest from 1.0 to **1.1**, even if subsequent work is cancelled/deferred. Older runtimes reject 1.1, and switching back to `SlicedAppend` does not downgrade a store.

Both compaction modes require the mutation-WAL protocol, selected by the repository provider. Raw-store callers must select it explicitly. A null schedule preserves legacy automatic scheduling; configuring a policy does not itself start another worker. `EnableBackgroundMaintenance = false` leaves polling to the application.

`ICompactionMaintenance<T>` exposes advisory estimates and manual execution. Policies can use explicit activity/window hints; budgets can be shared between stores on the same volume. Manual work still obeys retention, reader and free-space safety. Checkpoint/publication/retirement pauses remain, and some metadata I/O is outside the copy-byte budget.

Maintenance summaries report physical work rather than logical entity changes. Moving a record does not advance its revision or emit Created/Changed/Deleted. Reclaimed bytes mean observed net reduction, not simply all deleted-file bytes; concurrent growth and retained history affect the result. Failed retirement is observable and may leave a partial cleanup. [Full maintenance configuration and recovery rules](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/compaction-maintenance.md).

## Durability, performance and ownership

Ordinary single saves/deletes use the owning stripe's atomic append and still wait for the configured durability policy. `SaveManyAsync` and explicit transactions retain coordinated atomic commit, including batches containing one item. Single-write transaction counters therefore differ from explicit-transaction counters.

Recovery reuses validated stripe results while keeping exclusive ownership. Bulk reads and scans reduce allocations and repeated metadata work while preserving checksums, complete-object materialization and guarded cache publication. These are workload-dependent improvements, not a universal SQLite ranking or a guarantee of zero GC/maintenance latency. [Fast-path details](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/storage-fast-paths.md).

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

## Upgrade from older previews

**Encrypted data from preview.8 or earlier requires a controlled upgrade.** Earlier readers cannot read the context-bound IDBE v3 format. See the [encrypted upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview9-release-notes.md).

Stop old writers and retain a verified full pre-upgrade backup, the older runtime, and all required keys. SegmentCore does not register `IEncryptionRotationOperation<TContract>`. For an encrypted store, temporarily enable `AllowContextlessPayloadMigration`, enumerate and materialize every record so the bounded compare-before-replace read path rewrites each contextless frame, checkpoint, and run `ISegmentCoreRepositoryMaintenance<TContract>.VerifyIntegrityAsync`. Reopen with the option disabled and enumerate every record again before considering the migration complete. Restore the complete pre-upgrade backup for rollback; do not transplant v3 files into an older store.

Legacy non-`IDB` typeless payloads are disabled by default and need an explicit trusted offline conversion. The default runtime-type allowlist contains concrete implementations declared in the contract assembly; pass an explicit `StoredRuntimeTypeAllowlist<TContract>` to `AddSegmentCoreRepository` for implementation types elsewhere. The plaintext IDB6 transition and optional SegmentCore engine-format 1.1 cleanup transition remain separate; switching back to `SlicedAppend` does not downgrade engine format 1.1.

## Further reading

- [Complete provider guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/segment-core-storage-provider.md)
- [Revision and metadata operations](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/envelope-revisions.md)
- [Retained editing and strategy examples](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/retained-editing.md)
- [Notification semantics and limits](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/repository-notifications.md)

## Versions and support

Use matching InterfaceDB package versions. [Preview.23 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/README.md)

InterfaceDB runs on managed .NET 10. The project plans future Rust engine work. Long-term C# support remains undecided, with no retirement date set.

[MIT license](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE) · [Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
