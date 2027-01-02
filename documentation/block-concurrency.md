<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# File, Blocks and OrderedTree under concurrent reads and writes

Measured on 25 December 2026 with the local [comparison runner](../experiments/BlockStorage/README.md#concurrent-point-reads-and-updates).
Blocks and OrderedTree remain experimental and excluded from NuGet.

**Use a short lock to publish committed locations. Keep older locations valid
for readers that already chose them.** In the sustained test with eight readers
and four writers, Blocks 8 KiB went from 35,024 to 1,016,091 reads/s while
durable saves went from 608 to 596/s. File delivered 50,097 reads/s and 333
saves/s on the same final build. This is a warm working set with 512 records.
A device with a different storage path or a working set larger than memory
can give different results.

The change fixed two separate File races and removed a source of blocking in
the experimental engines. It preserves per-key conflict checks, durable
publication, detached cached objects and the existing on-disk formats.

## How an update works

Suppose a reader has started reading B while another caller saves a much larger B.
A and C are unrelated keys. Moving every byte after B would force us to adjust
the addresses of C and every subsequent record. A delayed reader could then follow
an old address into somebody else's data.

The engines avoid that dependency. They publish one replacement after its durable
write. The table describes what a read keeps while the writer is active.

| Layout | State held by the reader | Work performed by the writer |
| --- | --- | --- |
| File | An open snapshot of the record file. A directory entry alone does not pin an unopened file. | The writer holds the record's sidecar lock through the revision check and publication, then replaces the cache entry. An unrelated key has its own lock. |
| Blocks | The committed group offset, sequence, byte offset and length. A raw multi-read captures the complete set of requested locations together. | A single writer appends a complete checksummed group and flushes it. The writer then updates only affected dictionary entries under one lock. Existing pages stay at their original offsets. |
| OrderedTree | A reference to an immutable root. Children and overflow payloads reachable from that root stay valid. | A single writer appends changed leaves, overflow data and the affected tree paths, flushes them and publishes a new root. Other leaves can be reused. |

A read that already selected B can finish with the old B. A new read after a
successful save must see the replacement or a later committed revision. Saving
an older detached copy still goes through the existing conflict check. This
preserves the distinction between an edit in progress and a committed change.

### Scope of the guarantees

- The experimental stores have one append owner per file. Distinct waiting
  puts can share a flush. Explicit batches and deletes keep their commit
  boundaries. The writer keeps revision protection until commit. A failed
  submission or durability barrier still faults the session.
- An ordinary raw multi-read or raw scan of either experimental store uses
  captured locations or a captured root. Scans release their read slots
  before yielding, so a consumer can save. Protected reads still go through
  the verifier. Separate repository calls, indexed queries and typed scans
  composed of multiple windows have no additional transaction-wide snapshot.
- File saves have a per-file publication boundary. A real delete can remove
  an unopened file between a key lookup and the open. The File bulk API can
  report partial completion. These semantics are unchanged.
- A long-running session keeps superseded pages on disk. Reclamation remains
  [exclusive offline compaction](../src/InterfaceDB.Storage.Blocks/README.md).
  Address reuse during live reads would need a separate mechanism to track
  old readers. There is no live page recycling in this change.

## What failed and what changed

1. A [delayed read](../tests/InterfaceDB.Storage.Blocks.Tests/StorageConcurrencyTests.cs)
   used to prevent an unrelated read or publication from completing on Blocks
   and OrderedTree. The new locks cover location or root capture and publication.
   Physical reads, checksums, payload copies and tree rebuilding run outside those
   locks. Cache accounting has its own lock. Eviction drops a reference and does
   not mutate the page an active reader is using.
2. File reused a metadata object in place. A late read could put its old revision
   back into that object after a newer save. File now publishes a fresh metadata
   entry, so the late reader can only finish against the earlier entry. The
   [regression test](../InterfaceDb.Tests/CommittedCacheIsolationTests.cs) covers
   both Durable and Performance. This test reproduced stale metadata. It did
   not demonstrate lost bytes on disk.
3. During an update-only Windows run, opening an existing File record briefly
   threw `FileNotFoundException`. The catalog still contained the key and an
   immediate second query succeeded. This also reproduced on the original
   library. The built-in File reader now checks only a missing open of the exact
   target. It takes the same key's sidecar lease when a writer is present, or
   reopens a target that has already reappeared. It retries the open once.
   It never repeats a save or deserialization. Missing dependencies still fail,
   genuine deletes still return absence and a cancellation interrupts the wait.
   The [controlled replacement test](../InterfaceDb.Tests/FileConcurrentDeleteTests.cs)
   failed on the earlier code. A separate stress run observed a real low-level
   miss with the fix active and verified all 128 records after 16,128 updates.
   The recovery path depends on the built-in sidecar lock capability. Custom
   coordinators keep their own open and publication semantics.

### Limits and operating systems

`MaximumParallelReads` defaults to 8 per experimental session. The typed
registration uses the lower of that setting and the normalized
`StoragePolicy.MaxReadConcurrency`. A limit of one still allows a writer
to append during a read. Cache capacity bounds retained entries. Concurrent
operations also need memory for in-flight pages and caller-owned results.
The persisted page size, serializer, durability setting and on-disk formats
are unchanged.

On Windows the experimental stores try to open one additional read-only
handle to the same file with [ReOpenFile](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-reopenfile).
This separates the writer's flushes from
[synchronous I/O on a shared handle](https://learn.microsoft.com/en-us/windows/win32/fileio/synchronous-and-asynchronous-i-o).
A failed reopen falls back to the original handle. Exclusive offline work
uses the original handle. Unix continues using positional reads on the
original file. Shutdown drains active read windows before closing handles.

## Measurements

The comparison used a Windows 10 build 19045 workstation with an AMD Ryzen 9
3950X (32 logical processors), Samsung 980 PRO NVMe and .NET 10.0.14. It
measures the typed local repository with MessagePack, live search indexes,
`MetadataOnly`, durable saves, no persistent index catalog and eight as the
configured read and write concurrency. The timed calls do not use a network or
external database. Windows can keep files in memory. The figures describe
warm application calls and include validation work in the rates.

The [source manifest](benchmarks/block-storage/concurrency/source-manifest.json)
identifies the original working tree and the revised build. Both used the same
Release workload assembly. The [phase data](benchmarks/block-storage/concurrency/phases.csv)
retain every measured round. The [run record](benchmarks/block-storage/concurrency/validation.json)
includes the build order, test counts and non-timed checks.

Each provider starts with 512 records, 16 of them frequently overwritten. Every
writer owns different keys. Each fourth update changes the binary field to
20,000 bytes, with the others at 128 bytes. Readers alternate between those 16
keys and the whole dataset. Each phase starts all workers together. Readers in
mixed phases continue until the last writer finishes. The number of reads is
therefore variable. The aim is to compare throughput under load, including any
cost to writers. A separate race checks conflicts on the same revision.

### Sustained runs

The runner made two passes per build in final, baseline, baseline, final order.
Each pass included one warmup and five measured rounds with the phase order
rotated. A write phase made 256 durable saves. Read-only phases made 32,768
reads. Rates below are medians of ten phase results. Both experimental layouts
had an 8 MiB page or leaf budget. A small working set fits in that budget.
Each store reopened with 512 exact records after 4,608 changes including warmup.

**Eight readers with four writers**

| Layout | Before reads/s | Final reads/s | Read ratio | Before saves/s | Final saves/s | Change |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| File | 51,769 | 50,097 | 0.97× | 393 | 333 | -15.3% |
| Blocks 8 KiB | 35,024 | 1,016,091 | 29.01× | 608 | 596 | -2.0% |
| OrderedTree 8 KiB | 678,494 | 816,436 | 1.20× | 567 | 586 | +3.4% |

**Latency with eight readers and four writers**

The harness timed every save and one read in 31 for each reader. These are
medians of the ten within-phase percentiles. A phase with more completed
reads has the same weight as any other phase. The numbers are not pooled
request percentiles. Each cell shows before → final.

| Layout | Read median, µs | Read p95, µs | Save median, ms | Save p95, ms |
| --- | ---: | ---: | ---: | ---: |
| File | 118.0 → 115.9 | 233.9 → 227.3 | 9.60 → 10.46 | 16.67 → 20.75 |
| Blocks 8 KiB | 13.8 → 4.6 | 3,046.1 → 12.3 | 6.35 → 6.47 | 7.40 → 7.37 |
| OrderedTree 8 KiB | 3.2 → 4.4 | 8.1 → 10.0 | 6.83 → 6.52 | 8.17 → 7.62 |

**Other workloads, before → final**

| Layout | 1 reader, reads/s | 8 readers, reads/s | 4 writers, saves/s | 8 readers and 1 writer, reads/s | Same workload, saves/s |
| --- | ---: | ---: | ---: | ---: | ---: |
| File | 13,568 → 13,828 | 67,426 → 67,641 | 480 → 403 | 60,218 → 60,799 | 164 → 167 |
| Blocks 8 KiB | 614,752 → 618,890 | 547,178 → 1,389,169 | 640 → 630 | 156,690 → 1,023,675 | 300 → 300 |
| OrderedTree 8 KiB | 607,015 → 567,478 | 1,350,077 → 1,370,731 | 633 → 627 | 661,802 → 823,259 | 292 → 299 |

The biggest change was the time a Blocks read could spend queued behind
other work. Its within-phase read p95 varied from about 50 to 3,131 µs in
the original runs. The final runs ranged from 11.7 to 13.4 µs. The read-only
single-worker rate barely changed. Moving work out of the lock helps when
operations overlap.

OrderedTree handled more mixed operations overall, while its single-reader
rate fell about 6.5% and its sampled mixed read p95 rose from about 8 to 10 µs.
A higher aggregate rate need not improve every individual request. The
Blocks save rate fell 2.0% under the heaviest mixed load. The changed build
was serving about 29 times as many reads per second in that test.

### Short runs by page size

The shorter test covered seven variants with 32 saves per write phase and
2,048 reads per read-only phase. The table uses eight readers and four
writers and shows medians of 15 rounds per build across three processes.
The no-retention variants use zero engine cache bytes. The operating system
cache and temporary read windows remain available. Short phases are more
sensitive to scheduling, in particular to which reader first encounters a
large value. Their rates should be compared within this table.

| Layout | Before reads/s | Final reads/s | Read ratio | Before saves/s | Final saves/s | Change |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| File | 43,370 | 39,964 | 0.92× | 348 | 343 | -1.5% |
| Blocks 4 KiB | 30,588 | 498,385 | 16.29× | 595 | 570 | -4.1% |
| Blocks 8 KiB | 39,994 | 647,565 | 16.19× | 614 | 606 | -1.3% |
| Blocks 16 KiB | 37,128 | 655,577 | 17.66× | 615 | 616 | +0.1% |
| OrderedTree 8 KiB | 88,348 | 316,205 | 3.58× | 576 | 598 | +3.8% |
| Blocks 8 KiB, retention off | 3,202 | 90,056 | 28.12× | 605 | 615 | +1.7% |
| OrderedTree 8 KiB, retention off | 12,382 | 86,518 | 6.99× | 525 | 600 | +14.4% |

The short mixed results favor 8 and 16 KiB for this workload. Their 1.2%
read-rate gap is too small to establish a universal page-size rule. The
4 KiB single-reader rate fell from 357,792 to 322,631 reads/s. With page
retention disabled, Blocks 8 KiB rose from 3,202 to 90,056 mixed reads/s
while its eight-reader, read-only rate fell from 149,368 to 136,984 reads/s.
Keep the block size a creation-time option. Use the storage policy to bound
read concurrency, then measure the target workload.

### File write follow-up

The sustained run showed 15.3% fewer File saves/s with eight readers and
four writers. The short runs showed a 1.5% drop in the same profile. We ran
an additional File-only diagnostic to test whether the larger difference
followed the library.

This diagnostic held the runner and all other dependencies fixed, changing
only `Idb.Libraries.dll`. It alternated builds, using 512 records, 16 hot
keys, one warmup, then four rounds each of four writers with zero and eight
readers. Each phase made 256 saves. The original build failed one of its
four runs with a missing key in a workload containing no deletes. The other
three original and all four revised runs passed their exact reopen check.
The [diagnostic phase data](benchmarks/block-storage/concurrency/file-phases.csv)
include all completed runs. The failed attempt is in the
[run record](benchmarks/block-storage/concurrency/validation.json).

| Four writers | Median saves/s | Mean time per save | Prepare | Publish | Remaining work |
| --- | ---: | ---: | ---: | ---: | ---: |
| Original, no readers | 459 | 8.59 ms | 5.65 ms | 1.37 ms | 1.57 ms |
| Revised, no readers | 459 | 8.64 ms | 5.59 ms | 1.47 ms | 1.59 ms |
| Original, eight readers | 389 | 10.16 ms | 6.02 ms | 2.00 ms | 2.14 ms |
| Revised, eight readers | 380 | 10.41 ms | 5.94 ms | 2.20 ms | 2.26 ms |

Each mean is per individual save. Writers overlap. Preparation begins at
`IFileProposalWriter.CreateProposal` and ends when the record reaches
`IFilePublication.Replace`. It includes serialization, the real write and
stream flush. Publication times the real replacement call, including waits.
The remainder includes the revision check, sidecar and cache work. The
diagnostic counted one preparation and one publication per successful save.

The larger File slowdown did not repeat consistently. The focused mixed
test was about 2.3% slower. Publication accounted for about 0.20 ms of the
0.25 ms higher mean save time. The samples vary, so this does not establish
a fixed cost for the change. Retain the correctness fixes and continue to
measure File writes on the target workload.

## Validation

| Check | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Windows affected selection | 521 | 0 | 0 |
| Windows full core | 642 | 0 | 12 |
| Windows Blocks and OrderedTree | 143 | 0 | 0 |
| Linux full core | 649 | 0 | 5 |
| Linux Blocks and OrderedTree | 143 | 0 | 0 |

The Windows affected selection overlaps both full suites. It also covers
selected SegmentCore, Atlas, repositories and migration tests. The Linux
run used the .NET 10 SDK in an unprivileged local container. The integration
test process used a native launcher compiled from the same `Program.cs`
with the Release dependencies. Skips depend on platform and file-system
capabilities. Timings in this report are from Windows only.

- Every same-revision race produced one successful save and one conflict
  across File, Blocks and OrderedTree with metadata, strong and weak caches.
  Point reads and indexed lookups agreed after reopen.
- [Raw session tests](../tests/InterfaceDB.Storage.Blocks.Tests/ConcurrentRecordTests.cs)
  held an old read while another operation grew, shrank, deleted and reused
  keys. They also exercised cancellation, disposal, a failed flush, and a
  verifier and an enumerator re-entering the store with one read slot.
- The standalone File stress run checked 2,775,444 timed reads and 16,128
  saves including warmup with up to 16 readers and four writers. The final
  reopen verified all 128 records and the last revision of each key.

The comparison covers local concurrency. It does not qualify power loss,
mobile devices, network filesystems, live compaction, or cross-host writers.
The next useful measurement is a working set larger than the page cache on
the target device, using its real payload sizes and reader-to-writer ratio.
