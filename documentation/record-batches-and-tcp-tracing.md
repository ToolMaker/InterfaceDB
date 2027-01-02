<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Exact ID batches and TCP diagnostics

> **Preview.24.** Check the [upgrade requirements](current-runtime.md) before using the reader and events.
> Use matching client and host builds for the TCP examples.

## Read records by their physical IDs

Use this API when you already have the exact IDs, such as the records listed in a saved order.
Take each ID from `Envelope.EnvelopeCacheKey`. A business key can identify a group of records.
Keep using `QueryManyByStorageKeyAsync` to retrieve the group.

```csharp
using Idb.Libraries.Abstractions.Services.Repository;
using Microsoft.Extensions.DependencyInjection;

// "orders" is the key used to register this repository. IOrder is the stored contract.
var reader = services.GetRequiredKeyedService<IRecordBatchReader<IOrder>>("orders");
var ids = new[] { firstId, secondId, firstId };
var rows = await reader.GetByRecordIdsAsync(ids, cancellationToken);
var second = rows[1];  // null if the second ID is absent from this view
```

- The returned list has one slot per input ID, in order. Repeated IDs share the same result
  **within this call**. Changing that instance affects its other slots. Save edits explicitly.
- Supply at most 1,024 slots including duplicates. An empty list returns an empty result.
  Blank IDs are invalid. TCP also rejects internal keys and private scope prefixes.
- The repository snapshots the input list before asynchronous reads. Missing records produce
  null slots. Validation, authorization, cancellation and transport failures can fail the call.
  A known ID grants no access by itself.
- Use the keyed service when several repositories implement the same contract. For the
  default registration, inject `IRecordBatchReader<IOrder>` directly. This capability is
  separate from `IRepository<T>`. A decorator must implement or forward the capability
  through its own access rules.

| Registration | Behavior |
| --- | --- |
| Memory, File, SegmentCore, Atlas, Titan and OrderedTree | Uses the provider's physical reads, its read window and its usual visibility rules. Local windows do not add a new cross-record transaction. |
| Storage migration | Goes through the normal startup and availability checks and uses the selected repository. |
| Online TCP | Reads the selected IDs under one authenticated lease. It checks revisions and uses the existing object serializer. |
| Composed local and remote or peer repositories | Use their normal read and synchronization APIs. No direct route to a backing store is added. |

### How the TCP request runs

For a single unique ID the client uses the [point lookup](tcp-repository.md#choosing-a-read).
With several unique IDs, a keyed opaque session fetches the clock and the requested records
using bounded `GetMany` windows. A response size rejection can split a window. The lease
remains active across the split. Smaller negotiated limits still apply. A projected session
uses individual approved views with their own revision receipts. A provider without batched
key reads can use individual reads on the same lease.

The client checks results before exposing the list. A native committed view pins the
generation while the list is fetched. Other stores retain the protections of their lease.
No request waits for more application callers to fill a batch.

## What changes on the wire

The existing frame format, individual integrity checks, correlation IDs and application
permissions still apply. These optimizations apply only on eligible paths.

- **Point reads.** An attached clock and ID request can receive admission, the result and
  the idle decision together in a small TLS write. The host caps the group at 16 KiB.
  It sends admission separately before waiting on asynchronous work. Large replies and
  failures keep their own delivery paths. Subscription notifications never wait for a
  following database command.
- **Existing-record saves.** With [concurrent updates](tcp-repository.md#concurrent-updates-to-different-records)
  negotiated for one existing record, the client can send the clock and record lookup
  together with a request for one revision. A small pending change set that includes that
  record can share the lookup when it fits. The client still validates the results,
  permissions, expected revision and grant. It can send the resulting mutation and lease
  release together. Each still has its own reply. An interrupted commit reply leaves the
  outcome unknown. A missing release after a confirmed commit only costs the reusable
  connection. Never replay an uncertain save automatically.
- **Search.** Multiple searches in the same authorized scope can read a matching published
  index concurrently. Each client reads payloads and pages from its own view. Refresh waits
  for current candidate selection to finish. An older snapshot that overlaps a newer
  publication can build a private view. Reset, eviction, unsupported change tracking and
  per-query projections keep their conservative paths.

Use `SaveManyAsync` only when the application needs one atomic operation. The grouped
single-record path preserves separate outcomes for separately submitted saves.

## Reading the counters

Enable the following EventSource providers at **Verbose** in a separate diagnostic run.
Keep the same workload with tracing off as a control. Capture both processes when the
client and host run separately. These events carry numeric values only. Durations use
`TimeSpan` ticks, with 10,000 ticks per millisecond. Nested phases overlap.

### InterfaceDB-Transport-Phases

| Event | Interpretation |
| --- | --- |
| `RepositoryAdmission` | Wait for this client repository instance to own its request stream. |
| `HostAdmission` | Host admission time. Path 1 uses a native committed view, 2 the shared scheduler, 3 the ordinary scope lease. Decision 0 means granted, 1 waited, 2 busy. |
| `ReplyWait` | Each client reply read. Operation 0 is admission, 100 release, otherwise the numeric `EncodedStoreCommand`. A dependent value of 1 starts a new exchange. A value of 0 can still incur a wait for bytes. |
| `FrameWrite` | One completed stream write, its first wire kind, logical frame count and encoded bytes. TLS or TCP may split the write into multiple packets. |
| `FrameSend` | First wire kind, bytes and elapsed stream-write ticks. A completed write does not confirm delivery or persistence. |
| `FrameRead` | Verified wire kind, operation, total frame bytes, ticks for the first stream read, remaining header, body and verification plus protocol decoding. An operation of 0 can mean no operation was available. |
| `FrameBodyRead` | Number of body reads, then body offset, byte count and duration of the slowest one. The offset excludes the 44-byte frame header. Emitted once per verified frame before `FrameRead`. |
| `SearchIndexWait`, `SearchIndex`, `SearchPage`, `SearchDrain`, `JournalGate` | Index coordination, index work, page payload and assembly, draining and journal waits. |
| `UpdatePreparation`, `UpdateQueue`, `UpdateDispatch` | Preparation and per-participant queue time, followed by group size and payload bytes per dispatch. Count group membership at dispatch. Several queue events can describe the same group. |
| `HistoryRead`, `HistoryCommit` | Bytes read and decode count, then encoded history bytes and entries per confirmed journal commit. A cache hit can avoid a decode. Retention rules are unchanged. |
| `BatchVerification` | Number of submitted rows, whether checks began while a reply was pending (1 or 0), and elapsed ticks. Verification can overlap the request. Count the elapsed time once. A verification event alone says nothing about commit success. |
| `HistoryLayout` | Encoded journal bytes, retained entry bytes and newly included entry count before storage. A retained entry is counted even when its bytes are copied from the previous document. Match with `HistoryCommit` before attributing a successful write. |

For an eligible typed read, check `HostAdmission` for path 1. A search on this
path can finish while another session flushes a write. It does not take a writer
slot, so it should emit neither `SearchDrain` nor a `JournalGate` wait. A
`RepositoryAdmission` wait can still mean two operations are using the same
client instance. `SearchIndexWait` measures coordination during candidate selection.

The first read uses the normal header buffer. No extra one-byte read is sent.
An idle host may already be waiting for the next request, and a client may be
waiting while the host receives and commits the previous one. Stream times
include TLS and scheduling. A long first read alone cannot identify the cause.
The longest body read is part of the body interval. Never add it again, or
subtract times on separate process clocks. Reproduce with one active request
when assigning an event to a call. Concurrent streams can interleave events
and the trace intentionally omits session and record identifiers.

### InterfaceDB-Storage-Phases

| Event | Interpretation |
| --- | --- |
| `GrowingWrite` | Bytes and elapsed time for a new proposal or extending write. This includes logical growth. Filesystem allocation can happen at a different time. |
| `Barrier` | Kind 1 is an explicit flush, 2 write-through, 3 publication, 4 directory synchronization. Write-through time is already included in its write. |
| `ProposalScan` | Number of guarded File lookups served by one directory scan and the elapsed time. |

File codes are 1 for a File proposal, 2 for SegmentCore data, 3 for a SegmentCore
participant commit journal, 4 for an Atlas group, 5 for an Atlas transaction commit,
6 for Titan, 7 for OrderedTree and 8 for the SegmentCore mutation write-ahead log.
For SegmentCore transactions,
check which protocol the store uses. With a mutation log, the durability barrier
can be on file 8 even when the data stripes have no flush in that phase.
The events cover the instrumented write paths. They cannot certify a physical device flush.

On a case-sensitive Linux File store, requests arriving during a directory scan may share
the **next** scan after taking their record guards. A lookup never uses an earlier absence as
proof that no proposal exists. Windows keeps targeted filename enumeration. The existing
proposal format, write and delete ordering, atomic publication and durability settings apply.

See the [typed comparison guide](../StorageBenchmarks.Transactions/ProductionGate/SQL_COMPARISON.md)
for a correctness run before collecting timings.
