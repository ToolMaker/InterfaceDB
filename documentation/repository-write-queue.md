<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Submit a save and observe it later

Use `await repository.SaveAsync(draft, token)` for a normal save. Keeping that
`ValueTask` and awaiting it once later also works when the call returns promptly
and the caller can leave the draft untouched. A storage engine can perform
synchronous work, including a durable flush, before the call returns.

Use `IRepositoryWriteQueue<T>` when an application needs a bounded handoff,
a private copy or a reusable completion task. A local queue lives in the
application process. With a TCP repository it lives on the client.

## Register the queue

Register it after the keyed repository. The extension uses the repository's
singleton or scoped lifetime. Keep each queue within one database, login and
authorization scope. Dispose the DI container or scope asynchronously.

```csharp
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

services.AddRepositoryWriteQueue<IOrder>("orders", new()
{
    MaximumPending = 32,
    MaximumPendingBytes = 4 * 1024 * 1024,
    MaximumConcurrentSaves = 4,
    OnFailure = error => logger.LogError(error, "Queued order save failed")
});
```

Inject the keyed queue with `[FromKeyedServices("orders")] IRepositoryWriteQueue<IOrder> writes`.
For a manually owned repository, construct a `RepositoryWriteQueue<IOrder>`
with the repository, an `IWriteSnapshotter<IOrder>` and the options. Dispose it
before its repository, transport or login expires.

```csharp
if (!writes.TrySubmit(draft, out var confirmation, token))
{
    // Capacity was full. Keep the draft and offer to save it later.
    return;
}

ShowPending();
var committed = await confirmation;
ShowSaved(committed);
```

* **Accepted** means the queue holds an isolated copy in RAM. A crash can
  lose it. The caller may edit the original after submission. Only the result
  receives the accepted identity and revision. Base the next edit on that
  result. Submitting the prior revision again can produce a conflict.
* **Completed successfully** has the exact guarantees of the configured
  repository's save. Use durable storage for durable confirmations.
  The queue does not strengthen memory, buffered or write-behind semantics.
  A durable engine may group independent puts behind a shared flush.
  Existing read snapshots can continue to see an older version.
  `Status.Unchanged` counts the subset of `Status.Succeeded` reported as
  [unchanged](unchanged-saves.md). These results keep their current revision.
  Count actual committed changes separately when measuring write throughput.
* **Failed** is reported on the task and counted in `Status`. Supply a
  short, nonblocking `OnFailure` callback for unattended submissions.
  A lost acknowledgement, interrupted flush or post-commit failure can
  leave the outcome uncertain. Reconcile with fresh authoritative state
  and an application operation ID before considering a retry. A newer
  revision alone cannot identify the winning write. The queue never retries.
* **Cancelled** before admission leaves no submission. After admission
  `await confirmation.WaitAsync(token)` cancels only that wait. Retain the
  original task to learn the result. `DrainAsync` waits for all work admitted
  before the call, including failures. Disposal closes admission and drains.
  Inspect the individual results or the failure count as well.

The default allows one active save. Increase it only for repositories and
sessions supporting independent concurrent writes. The queue serializes
accepted edits to the same physical key. Other queues and direct writes can
race, so normal revision checks still apply. Use the repository's explicit
batch or transaction API for all-or-nothing work.

## Ownership and bounds

The standard `ScalarWriteSnapshotter<T>` accepts sealed auto-property models
containing immutable scalar values and ordinary byte arrays, with a plain
built-in envelope. It copies mutable arrays and extension data. New rows
without a physical key share one ordering slot. To prepare independent inserts
concurrently, register a keyed snapshotter **before** adding the queue and
supply a stable key, for example `new ScalarWriteSnapshotter<IOrder>(x => x.Number)`.
The selector must be side-effect free. Never edit a draft during capture.

Use a custom, thread-safe snapshotter for other models. It must isolate the
whole mutable graph including its envelope and preserve identity, state,
revision, metadata, edit preconditions and authorization bindings. Reject a
model if those requirements cannot be met. Use the issuing session directly
for retained edits or opaque record handles with session-bound proof.

The pending count and logical byte budget cover accepted work including active
saves. Memory used by the runtime, concurrent capture attempts, serialization,
storage buffers and completed tasks retained by the application is additional.
A single snapshot larger than the entire budget throws immediately.
