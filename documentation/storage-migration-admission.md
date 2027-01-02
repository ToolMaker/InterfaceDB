<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Writable partial availability during storage migration

This page describes [preview.24](current-runtime.md). Use the normal
[storage migration](storage-migration.md) setup for a complete handover. Its
default is `IncompleteMigrationBehavior.Block`.

## Choosing when to publish

Use `ContinueWithAvailableRecords` with an `IStorageMigrationAdmission` policy
to make a verified subset of a **current-format** store available for reading and
writing. A policy can defer valid records by key. It cannot change values, assign
revisions, or bypass validation. Corruption, a missing source, an unsupported
format or an uncertain commit still stops the operation.

The coordinator validates the entire inventory first. It offers the policy the
unpublished candidates in ordinal order. The result must be a subset of distinct
keys from that list. On retries the persisted pending list determines which keys
can be reconsidered. No policy means admit all remaining candidates.

For example, this policy releases up to 256 more keys per attempt. The bound
applies to imports. Each attempt still has to validate the source and the receipt.

```csharp
using Idb.Commercial.Repositories.StorageMigrations;

public sealed class AdmitWindow : IStorageMigrationAdmission
{
    public ValueTask<IReadOnlyCollection<string>> DeferAsync(
        IReadOnlyList<string> candidates, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyCollection<string>>(
            candidates.Skip(256).ToArray());
    }
}
```

Register the policy at the composition root. In the factory for `AddStorageMigration`,
pass `admission: sp.GetRequiredKeyedService<IStorageMigrationAdmission>("messages")`
to `StorageMigration<T>` and pass the updated options.

```csharp
services.AddKeyedSingleton<IStorageMigrationAdmission, AdmitWindow>("messages");
var options = existingOptions with
{
    IncompleteBehavior = IncompleteMigrationBehavior.ContinueWithAvailableRecords
};
```

## Safeguards during a partial handover

- Published keys belong to the application. Edits, additions and deletes survive
  restarts and retries. Importing a record does not raise a new application create event.
- The repository reserves pending physical keys. The built-in providers also protect
  new identities in the same logical group while its suffixes are pending. An existing
  available identity in the group remains writable. Retry holds application mutations
  while it imports, and readers can see committed data.
- `AvailableRecords` counts released source records. Application edits can change
  the number of live records. Use `IRepositoryDataAvailability` before running a
  full export or synchronization. Resilient, local/remote and peer synchronization
  require a complete inventory. Missing pending keys never imply deletion.
- Unpublished records and the original source stay in place until the verified
  handover. Configure [retirement](storage-migration-retirement.md) separately.
- An explicit `RetryAsync` or the next configured startup continues the migration.
  After an uncertain provider failure use fresh provider instances and the same receipt.
  Never erase a receipt or skip an unfinished contract version.

Register the logical repository with `AddStorageMigration` after its private providers.
This composes key reservations with the provider's existing identity factory; consumers
still depend on abstractions. Do not expose raw source/destination registrations to
application code. Custom destinations must supply equivalent mutation admission and
current revision-floor capabilities before opting into partial availability, through
`IStorageMigrationWriteReservations` and `IStorageMigrationDestination<T>.ReadRevisionFloorAsync`.

```csharp
var repository = provider.GetRequiredKeyedService<IRepository<IMyContract>>("messages");
var migration = provider.GetRequiredKeyedService<IStorageMigrationProgress<IMyContract>>("messages");
await repository.InitializeAsync(cancellationToken);
// Show migration.Progress.PendingRecords when Phase is Incomplete.
// Healthy records can now be queried, saved, added or deleted through repository.
await migration.RetryAsync(cancellationToken); // Explicit continuation for pending records.
```

The receipt records ownership and reservations. Check the serialized size for
your own key lengths, encryption and cleanup configuration. The File receipt
limit defaults to 16 MiB. Unsupported receipt formats are rejected on read and
before replacement. Increase the limit when required before retrying.

## Review items retained for decision

| Item not adopted | Current disposition |
| --- | --- |
| Require every valid empty source to opt in | Rejected; valid existing empty stores remain supported. Missing folders must still fail. |
| Remove the migration registration globally after one release | Rejected for pending/skipped-release installations. Per-installation retirement is now implemented; see the follow-up. |
| Disable ordinary File watchers, hydration or all earlier initialization | Rejected; preserve normal File behavior and use fresh migration inventories. |
| Restart the process after every error or cancellation | Rejected; safe preflight failures can be retried. Faulted destination providers still require fresh instances. |
| Delete all unkeyed DI services | Rejected; gate owned aliases, preserve unrelated registrations and capabilities. |
| Drop read-back or weaken completed-startup verification | Deferred unless equivalent integrity guarantees are demonstrated. |
| Automatic fallback, abort/quarantine or receipt deletion | Not added. Verified original-source cleanup after completion is now authorized; unknown, changed and unmigrated records remain protected. |
| Silently rewrite all revisions | Rejected. Preserve every source revision and reject stored records without a positive revision. |
| Concurrent imports | Deferred pending measurements, bounded memory and provider/serializer/transform concurrency qualification. |
| Change TCP retry or feedback safeguards to hide the intermittent timeout | Rejected without a reproduced cause; add targeted diagnostics if it recurs. |

Recommended follow-up priorities: controlled recovery ergonomics, consistent configured
same-provider startup orchestration outside this coordinator, then measured parallel
imports and equivalent-integrity startup checks. Physical power loss, Android and
large-store qualification remain separate validation work.
