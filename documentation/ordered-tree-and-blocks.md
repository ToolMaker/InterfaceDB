<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Blocks and OrderedTree storage experiments

Measured on 25 December 2026. Both storage implementations are opt-in, local and excluded from NuGet.
[Registration and maintenance](../src/InterfaceDB.Storage.Blocks/README.md) ·
[Reproduce the experiments](../experiments/BlockStorage/README.md) ·
[Concurrent reads and writes against File](block-concurrency.md) ·
[Previous Blocks baseline](block-storage-experiment.md) ·
[Evidence](benchmarks/block-storage/ordered-tree/)

## Recommendation

**Continue with Blocks for mixed workloads. Keep OrderedTree for workloads that read
nearby physical keys after out-of-order writes.** Keep existing applications on their
current provider until the experiments meet their maintenance and recovery requirements.

- In the controlled Blocks comparison, eight writers completed 64 independent inserts
  with **16 data-file flushes instead of 64**. Elapsed time per item fell from 3.173 to
  0.770 ms, about **4.12 times the throughput**. A lone insert saw no benefit.
- With shuffled writes and no retained pages, OrderedTree fetched 128 neighboring keys
  in **7 application reads** against **44** for Blocks. Its file was **7.75 times
  as large** before compaction. For dispersed keys Blocks needed fewer reads.
- Sorting live keys during offline compaction brought both engines to **6 reads** for
  those same 128 neighbors. This is useful when a maintenance window is available.
  It cannot recover the time or device writes already spent rewriting tree paths.
- Across all 19 typed variants, the final reopen verified all 10,064 expected records
  and their contents. A faster run with a wrong answer would have failed the fixture.

## What the public documentation contributed

Only public documentation was used for the InterSystems research. No trial, binaries,
internal structures or vendor data files were examined. OrderedTree is an independent
InterfaceDB design with a separate format. No interoperability or vendor performance
claim follows from these measurements.

| Public observation | Design choice tested here |
| --- | --- |
| [Caché global structure](https://docs.intersystems.com/latest/csp/docbook/DocBook.UI.Page.cls?KEY=GGBL_structure) describes related data blocks, pointer blocks, buffering, compression and separate large values. | OrderedTree routes by the greatest key in each subtree, compresses the common key prefix and stores large values separately. Unchanged large values can survive a neighboring edit without being rewritten. |
| [Object and index mapping](https://docs.intersystems.com/latest/csp/docbook/DocBook.UI.Page.cls?KEY=GGBL_sqlobj) describes separating the object data from its search indexes. | Both engines keep the existing serialized envelope opaque. InterfaceDB owns typed indexes and serialization. No extra conversion is introduced. |
| [Caché journaling](https://docs.intersystems.com/latest/csp/docbook/DocBook.UI.Page.cls?KEY=GCDI_journal) explains the relationship between journal flushing and synchronous commit. | Both experiments let independent queued puts share a file barrier. They publish committed locations only after the barrier succeeds. There is no relaxed durability mode. |
| [Managing global density](https://docs.intersystems.com/latest/csp/docbook/DocBook.UI.Page.cls?KEY=GSA_manage) discusses differences between ordered growth and later reorganization. | The tree packs sequential appends tightly, balances interior splits and supports explicit verified compaction. We measured both sorted and shuffled input. |

Blocks v1 keeps its on-disk layout. The new encoder writes directly into the final
page group, even when lengths or UTF-8 keys cross a page boundary. Recovery reuses
scratch buffers. Reads in physical order can reuse a page within the window with
no retained cache. An already ordered scan avoids another sort.

[OrderedTree](../src/InterfaceDB.Storage.Blocks/OrderedTree/README.md) appends changed
leaves, replacement paths and a checksummed root in one immutable transaction frame.
Its raw range API uses ordinal physical keys with an inclusive lower bound and an
exclusive upper bound. A property search such as `Score >= 500` still uses the typed
index. It does not become a primary-key walk automatically.

Both providers compose the existing embedded repository with a keyed session factory.
The envelope adapter opts into detached reads through `IRepositoryReadProfile`.
With an independent rollback witness, host-level reuse is disabled. Already verified
object-cache snapshots keep their normal semantics. New storage reads and writes
must verify the witness. Existing registrations and storage defaults are unchanged.

## What was timed

The [main comparison](benchmarks/block-storage/ordered-tree/comparison-10000.json)
ran on Windows 10 build 19045 x64, .NET 10.0.14, SDK 10.0.403, AMD Ryzen 9 3950X
(16 cores, 32 logical processors) and Samsung 980 PRO NVMe. It measures the in-process
typed local repository. There was no network, authentication, external database,
encryption or Protobuf in this timed workload. Encryption and Protobuf have separate
correctness tests.

Each variant used the same 10,000 four-field MessagePack objects with a 128-byte
binary field, the same key strategy, 256-record bulk batches, live indexes and
explicit data-file flushing. Persistent secondary catalogs and background maintenance
were off. SegmentCore and Atlas used their mutation WALs. SegmentCore used eight
stripes. The durability comparison covers flush requests. Hardware failure behavior remains unverified.

After the [small fixture](benchmarks/block-storage/ordered-tree/smoke-128.json) each
variant had its own 128-record warmup, one seed and one measured reopen with live
index rebuilding. Read statistics are medians of five warmed samples within a single
sequential pass. The OS file cache stayed warm. File sizes are logical lengths after
the mutations. This small dataset largely fits the experimental 8 MiB cache. A
cache-off label disables page or leaf retention for that engine. It does not clear
the OS cache. Tree accounting also charges estimated decoded metadata.

### MetadataOnly reads

Times in milliseconds. The points column covers 256 complete lookups. The range and
ordinal prefix each return 1,000 complete objects. The scan returns all 10,000.
The two 256-key control rows hold the read window constant and vary flush sharing.
Other experimental rows allow up to 2,048 small keys per eligible indexed read.

| Engine | Seed | Reopen | Points | Range | Prefix | Scan | MiB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| SegmentCore | 375.3 | 381.0 | 4.787 | 12.159 | 12.539 | 32.124 | 8.14 |
| Atlas | 433.2 | 359.7 | 3.041 | 3.115 | 3.927 | 33.328 | 8.41 |
| Blocks 16 KiB, one, 256 | 304.4 | 127.5 | 0.726 | 2.394 | 2.462 | 19.497 | 7.67 |
| Blocks 16 KiB, shared, 256 | 265.5 | 113.0 | 0.979 | 1.922 | 1.970 | 21.465 | 6.92 |
| Blocks 16 KiB, cache off | 243.0 | 74.5 | 4.697 | 1.002 | 1.796 | 16.975 | 6.92 |
| Blocks 16 KiB | 248.7 | 86.9 | 0.451 | 0.791 | 0.869 | 13.295 | 6.92 |
| Blocks 4 KiB | 227.8 | 85.2 | 0.546 | 0.901 | 0.804 | 12.965 | 4.32 |
| OrderedTree 8 KiB | 239.9 | 97.4 | 0.901 | 1.034 | 1.148 | 18.218 | 4.68 |
| OrderedTree 4 KiB | 226.3 | 78.7 | 0.579 | 0.887 | 0.875 | 12.904 | 4.13 |
| OrderedTree 8 KiB, cache off | 255.0 | 92.3 | 3.235 | 1.115 | 2.478 | 22.349 | 4.68 |

The reference timing also varied. SegmentCore's range took 12.159 ms here and
2.876 ms in the [earlier pass](benchmarks/block-storage/final-10000.json).
Do not infer a stable cross-engine speed ratio from that difference. The 4 KiB
Blocks range went from 1.487 to 0.901 ms and the scan from 18.301 to 12.965 ms
across the two runs. Several changes and run order differ between those passes.

### MetadataOnly writes

Each column covers 64 operations. Values are wall-clock milliseconds divided by
completed operations. The concurrent phase uses eight writers. This is a throughput
measure, separate from individual request latency. Flushes and logical growth bytes
refer only to that phase. Flush counting is attached only to experimental data files,
excluding the revision clock. Growth includes all files in the fixture directory.

| Engine | Insert | Update | Delete | Concurrent insert | Flushes | Growth bytes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| SegmentCore | 3.858 | 3.429 | 3.412 | 1.187 | n/a | 27,648 |
| Atlas | 3.706 | 3.332 | 3.476 | 0.812 | n/a | 28,672 |
| Blocks 16 KiB, one, 256 | 3.373 | 3.223 | 3.114 | 3.173 | 64 | 1,048,576 |
| Blocks 16 KiB, shared, 256 | 3.428 | 3.078 | 3.068 | 0.770 | 16 | 262,144 |
| Blocks 16 KiB, cache off | 3.373 | 3.135 | 3.368 | 0.875 | 16 | 262,144 |
| Blocks 16 KiB | 3.243 | 3.032 | 3.012 | 0.758 | 16 | 262,144 |
| Blocks 4 KiB | 3.241 | 3.019 | 3.077 | 0.763 | 16 | 65,536 |
| OrderedTree 8 KiB | 3.479 | 3.109 | 3.019 | 0.928 | 16 | 94,778 |
| OrderedTree 4 KiB | 3.199 | 2.990 | 2.970 | 0.749 | 16 | 66,224 |
| OrderedTree 8 KiB, cache off | 3.522 | 3.024 | 3.093 | 0.770 | 16 | 94,778 |

With the same 16 KiB page size and 256-key window, changing only
`MaximumPutsPerFlush` from 1 to 32 reduced elapsed time per concurrent insert by
75.7% and growth from 1 MiB to 256 KiB. Single inserts went from 3.373 to
3.428 ms. An idle writer does not delay a save to fill a group. Shared writes
still add more bytes than SegmentCore or Atlas in this workload.

Only already waiting single puts with distinct keys are combined. Repeated keys,
deletes and explicit transactions keep separate boundaries. A definitive capacity
rejection permits independent admission in queue order. An error after submission
faults the session and requires reopen. There is no automatic retry of an uncertain
write. Readers can see the prior committed state during a flush.

### Object caching

Same read units and mutation convention as above. The returned objects remain
independent copies. Changes to an object become visible on successful save.

| Engine | Cache | Points | Range | Prefix | Scan | Concurrent insert |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| SegmentCore | StrongObject | 0.396 | 0.561 | 2.884 | 22.593 | 0.984 |
| Atlas | StrongObject | 0.305 | 0.476 | 0.476 | 20.180 | 0.760 |
| Blocks 16 KiB, shared, 256 | StrongObject | 0.320 | 0.750 | 0.680 | 16.131 | 0.759 |
| Blocks 16 KiB | StrongObject | 0.327 | 2.574 | 1.805 | 14.998 | 0.760 |
| OrderedTree 8 KiB | StrongObject | 0.322 | 0.491 | 0.414 | 16.667 | 0.752 |
| SegmentCore | WeakObject | 0.326 | 2.794 | 0.459 | 26.104 | 1.076 |
| Atlas | WeakObject | 0.326 | 0.426 | 0.407 | 18.631 | 0.773 |
| Blocks 16 KiB | WeakObject | 0.417 | 1.067 | 0.429 | 20.951 | 0.754 |
| OrderedTree 8 KiB | WeakObject | 0.340 | 0.405 | 0.413 | 20.807 | 0.753 |

Atlas remained strong on cached point reads and weak-cache scans. The Blocks
16 KiB StrongObject range was slower with the larger window in the sequential
run. All five samples are retained, including 20.252 ms. Its StrongObject scan
also took 14.998 ms here versus 10.260 ms in the earlier run. These results warrant
a narrower check before attributing a slowdown to the window size.

### Indexed window check

The separate [rotated comparison](benchmarks/block-storage/ordered-tree/read-windows.json)
used 2,048 records with 1,000 matches, 12 warmups and 36 measured reads per variant.
It rotated and reversed the order of six open stores in each cache mode. Each cell
is the median / 95th percentile, in milliseconds. The suffix `-256` limits the
read window to 256 keys. The reference providers keep their normal read windows.

| Engine | MetadataOnly | StrongObject | WeakObject |
| --- | ---: | ---: | ---: |
| SegmentCore | 3.483 / 5.286 | 1.098 / 1.875 | 1.124 / 2.761 |
| Atlas | 4.140 / 4.972 | 1.090 / 1.929 | 2.175 / 6.906 |
| Blocks16K-256 | 4.299 / 5.672 | 1.718 / 2.257 | 3.267 / 7.439 |
| Blocks16K | 2.591 / 3.652 | 1.081 / 1.789 | 2.161 / 7.530 |
| OrderedTree8K-256 | 4.227 / 6.280 | 1.751 / 2.347 | 3.638 / 8.660 |
| OrderedTree8K | 2.573 / 3.768 | 1.078 / 1.762 | 2.096 / 7.184 |

On this fixture, the larger eligible window reduced the Blocks MetadataOnly median
by 40% and the StrongObject median by 37%. With StrongObject all four engines were
close. The Blocks WeakObject p95 increased slightly. Weak references can expire
between calls. The smaller fixture changes the fraction of matching records and
cannot replace the 10k result or explain every outlier.

The wider window stays conditional. The existing decoder limits work to 256 keys per
worker and eight workers. Large values, low-memory profiles, rotation-aware decoding
and single-worker reads keep the window at 64 keys or fewer.

## What key order changes

The [locality experiment](benchmarks/block-storage/ordered-tree/locality.json)
compares raw records in the two experimental engines. It seeded 2,048 keys with
256-byte values in batches of 64, changed 128 dispersed keys in eight batches,
then reopened. It requested 128 neighboring keys twice followed by 128 dispersed
keys. The table uses shuffled input and zero retained cache. Read counts come
from `ISegmentWindowReader`. They count calls within the application. OS cache
hits and physical I/O are separate.

| Engine | Seed bytes | Update bytes | Adjacent calls | Dispersed calls | Packed bytes | Packed adjacent calls |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Blocks8K | 786,496 | 65,536 | 44 | 75 | 606,272 | 6 |
| OrderedTree8K | 5,887,255 | 717,233 | 7 | 93 | 549,782 | 6 |
| OrderedTree4K | 4,044,610 | 370,180 | 14 | 101 | 549,684 | 10 |
| OrderedTree2K | 2,780,798 | 200,252 | 24 | 106 | 556,468 | 19 |
| OrderedTree1K | 1,890,241 | 128,247 | 56 | 122 | 576,003 | 44 |

At 8 KiB the tree read 38,069 bytes for those neighbors, compared with 360,448
bytes for Blocks. With a 64 KiB cache the second request needed no tree reads
and 44 Blocks reads. The tree paid for that locality by rewriting leaves and
their paths as unordered inserts arrived. Its file occupied 6,604,488 bytes
before compaction against 852,032 bytes for Blocks. Smaller leaves reduced
growth but needed more calls. With ordered input and the same subsequent edits,
the uncached adjacent counts were 6 and 11 respectively.

The [initial greedy leaf splitter](benchmarks/block-storage/ordered-tree/locality-greedy.json)
needed 19 calls for the shuffled tree case. Balancing interior splits brought that to
7. Its seed plus update growth also rose from 5,660,150 to 6,604,488 bytes.
The 8 KiB leaf favors locality. The Blocks default
stays at 16 KiB to keep existing v1 files usable. A 4 KiB page is worth trying
for a new small-record store.

### Maintenance and verification

Offline compaction sorts and rewrites the live inventory, then reopens the candidate
and compares every key, byte and count before replacement. It preserves the header,
encrypted envelope contents, application revisions and metadata. It requires exclusive
access, spare space for both images and a sorted key inventory. It publishes only
a smaller file. A crash can leave an ignored staging file. The storage layer never
performs a wildcard cleanup.

For the shuffled 8 KiB cases compaction reclaimed 28.8% of Blocks and 91.7% of
OrderedTree. The [first verification loop](benchmarks/block-storage/ordered-tree/locality-before-verification-batching.json)
reread the source one key at a time. The [final loop](benchmarks/block-storage/ordered-tree/locality.json)
compares bounded windows in either physical order, with at most 4 MiB of logical
payload per side or one larger record. Whole-operation counters include source and
candidate recovery, copying and verification.

| Shuffled, zero retained cache | Read calls before → after | Bytes read before → after | Allocated bytes before → after |
| --- | ---: | ---: | ---: |
| Blocks 8 KiB | 2,448 → 577 | 20,021,504 → 4,694,272 | 22,232,496 → 5,664,560 |
| OrderedTree 8 KiB | 2,739 → 798 | 21,146,715 → 10,460,734 | 25,541,064 → 8,597,400 |

The result varied with the cache. For sequential Blocks with 64 KiB retained,
calls went from 480 to 487 and allocation rose about 4.5%. For cached trees
the read counts stayed the same and allocation rose about 1%. These are raw
operation counters. The maintenance probes overlapped validation work, so their
one-off wall times are unsuitable for speed claims. All 20 layouts retained
the same verified records, final sizes and adjacent and scattered read counts.

## Large values and allocation

The [before](benchmarks/block-storage/ordered-tree/large-before.json) and
[after](benchmarks/block-storage/ordered-tree/large-after.json) probes used
64 values of 128 KiB, four explicit batches and zero retained cache. Both engines
used 8 KiB pages or leaves. Each number is the median process-wide allocation
in bytes across three runs after warmup. The read returns all 8 MiB. Input
construction and validation are outside the measurement.

| Engine | Write | Recovery | Read |
| --- | ---: | ---: | ---: |
| Blocks, before | 16,863,056 | 8,415,032 | 16,875,656 |
| Blocks, after | 8,480,400 | 2,122,840 | 8,404,960 |
| OrderedTree, before | 28,875,920 | 16,860,184 | 16,792,432 |
| OrderedTree, after | 8,486,992 | 78,024 | 8,400,640 |

The largest savings came from direct frame encoding, reusable scratch space,
pre-sizing large tree frames and verifying overflow bytes in chunks. A complete
multi-read still allocates the caller's private output. These are cumulative
allocations. Peak resident memory was outside this probe. A final Blocks write sample reached 62.7 ms,
so the allocation reduction does not establish a general latency improvement.

### Crossing the inline size limit

A separate [boundary fixture](benchmarks/block-storage/ordered-tree/overflow-final.json)
uses 64 equal-sized values and an 8 KiB leaf. For each value larger than 2 KiB,
the [first reader](benchmarks/block-storage/ordered-tree/overflow-before.json)
made separate header, body and checksum calls. Reading all 64 items jumped from
22 calls at 2,048 bytes to 193 at 2,049 bytes. The tree still needs to read the
leaf to find the 64 separate objects.

The [wider-buffer trial](benchmarks/block-storage/ordered-tree/overflow-wide-buffer.json)
requested one complete node at a time when it fit in 64 KiB. This reduced calls
at every eligible size. The extra copy and buffer clearing gave no consistent
elapsed-time gain at 32–64 KiB. The retained change limits this approach to
payloads up to 16 KiB. Larger reads keep the direct output path. Recovery already
owns a 64 KiB buffer and can check an entire node of that size, including its
12-byte overhead.

| Bytes per value | Earlier tree calls | Final tree calls | Final Blocks calls | Earlier → final tree recovery calls |
| ---: | ---: | ---: | ---: | ---: |
| 2,048 | 22 | 22 | 20 | 36 → 36 |
| 2,049 | 193 | 65 | 20 | 206 → 78 |
| 4,096 | 193 | 65 | 36 | 210 → 82 |
| 16,384 | 193 | 65 | 132 | 222 → 94 |
| 32,768 | 193 | 193 | 260 | 238 → 110 |
| 65,524 | 193 | 193 | 516 | 270 → 142 |
| 65,525 | 193 | 193 | 516 | 270 → 270 |
| 131,072 | 193 | 193 | 1,032 | 398 → 398 |

All sizes had one warmup and three repetitions per engine. The 2,049-byte case
read the same 132,950 bytes before and after. Blocks still needed fewer calls for
the smallest payloads. The ratios here describe file calls. With other validation in
progress, the accompanying timings are exploratory.

## Correctness and recovery

- The [Windows standard suites](benchmarks/block-storage/ordered-tree/windows-tests.txt)
  passed **2,861** tests with no skips, including the 115 provider tests.
  The same 115 provider tests also [passed on Linux](benchmarks/block-storage/ordered-tree/linux-tests.txt)
  as an unprivileged user on Ubuntu 24.04.4 x64, .NET 10.0.11, SDK 10.0.400.
  That run used the Windows-built Release assemblies. A second, independent
  [Ubuntu build and test](benchmarks/block-storage/ordered-tree/ubuntu-build.txt)
  compiled the source on Ubuntu 24.04.5 with SDK 10.0.401 and ran all 115 tests on
  .NET 10.0.12. Both ran without network access or elevated privileges. The full
  reference suites ran on Windows.
- The [clean build](benchmarks/block-storage/ordered-tree/clean-build.json)
  reconstructed dependencies from the validation commit and overlaid only the
  recorded source files. The Release harness built with warnings treated as errors.
  The 115 Windows provider cases also passed from this isolated checkout. All
  three experimental projects reported `IsPackable=false`.
- The [tests](../tests/InterfaceDB.Storage.Blocks.Tests/) cover both typed providers,
  detached copies, indexed predicates, two implementation types, subscriptions,
  conflict checks, cancellation, writer admission, shared flush failures, cache limits,
  malformed frames, multi-page keys, interrupted tails, random tree changes, ordinal
  ranges, exclusive open and verified compaction. They include MessagePack, Protobuf,
  context-bound encryption, metadata, revisions and an independent rollback witness.
- The [final small fixture](benchmarks/block-storage/ordered-tree/smoke-plans-128.json)
  also required `ExplainSearch` to report index use for the range and ordinal prefix
  after the measured phases. It verified 144 final records per variant. These checks
  run outside timed regions. The earlier 10k run validated all result objects but did
  not include a separate plan assertion.
- The [v1 compatibility check](benchmarks/block-storage/ordered-tree/blocks-compatibility.txt)
  used the earlier Blocks provider sources and the current shared library. The earlier
  provider wrote 512 encrypted MessagePack objects to 4 KiB pages. The new provider
  changed one, deleted one and concurrently added 64. The previous provider then
  read and verified all 575 remaining objects. This covers that v1 combination.
- The [cross-platform transfer](benchmarks/block-storage/ordered-tree/portability.txt)
  used both engines with MessagePack and Protobuf, AES-GCM, 4 KiB pages or leaves and
  StrongObject caching. Windows wrote 96 shuffled objects per combination. Linux
  opened a copy, verified it, updated 16, deleted one, added eight, compacted and
  closed it. Windows reopened the returned copy and verified 103 records per store.
  Checks covered exact revisions, extension metadata, Unicode text, key membership
  and binary fields up to 64 KiB. Both systems ran the same test assembly. This
  checks transfers of closed test stores without a rollback witness.
- In [separate processes](benchmarks/block-storage/ordered-tree/leases.txt), a second
  writer and a compaction attempt were both refused while each store was active
  on Windows and Linux. Both succeeded after the owner closed it. With Linux
  file locking disabled, both refused startup before creating data files. This
  does not qualify network filesystems or concurrent writers from multiple hosts.
- [Windows](benchmarks/block-storage/ordered-tree/crash-windows.txt) and
  [Linux](benchmarks/block-storage/ordered-tree/crash-linux.txt) each ran 20 forced
  process terminations across both engines, explicit eight-record transactions
  and eight independent writers. Every acknowledged record survived. No partial
  explicit transaction was visible. Some additional complete records survived before
  acknowledgement reached the parent. The 40 trials covered 1,162
  acknowledged records. The measured kills did not produce torn tails.
  Separate unit tests truncate the data deliberately to exercise that recovery path.
- [Windows](benchmarks/block-storage/ordered-tree/compaction-crash-windows.txt) and
  [Linux](benchmarks/block-storage/ordered-tree/compaction-crash-linux.txt) each ran
  six forced maintenance terminations during a copy, before replacement and after
  durable replacement. Before replacement the original file remained byte-identical.
  After replacement a smaller verified image remained. All cases preserved 23 live
  records and one deletion. All reopened stores accepted another write.

### Provenance and boundaries

The main pass used the working tree based on `832cfdd7851b7eff4902b5e95f6f7391ab805fe1`.
The [source manifest](benchmarks/block-storage/ordered-tree/source-manifest.json)
identifies the final validation files. An independent Studio change moved HEAD
during validation. The current harness includes later controls, common fixture
cleanup and plan assertions. The final changes to detached host reuse for protected
stores, offline compaction and overflow reads do not run in the timed 10k workload.
The final small fixture confirmed the functional path for all 19 configurations.
The 10k pass was not repeated after the targeted checks.
The [validation summary](benchmarks/block-storage/ordered-tree/validation.json)
maps the controls to their results.

The experiments do not include a production migration path, online space reuse,
a persistent secondary catalog, retained editing, backup tooling or generic TCP-host
registration. Recovery still checks file history. Compaction needs an exclusive
maintenance window. No hardware power-cut test, real mobile filesystem test,
large sustained workload, cold-disk run or remote-client comparison was performed.

## Next experiments

1. For a representative workload, measure how often physical keys read together
   are also close in ordinal order. A secondary index on an unrelated field may
   scatter reads across the whole tree.
2. For Blocks, measure smaller pages and maintenance frequency against the
   actual value sizes. Include bytes appended per logical update, the temporary
   space needed to compact, the time to reopen and per-request tail latency.
3. For OrderedTree, test a bounded set of changed entries per leaf before rewriting
   it. Require the same recovery and conflict guarantees. Measure lookup calls
   and bytes written together so a read win cannot conceal an excessive write cost.
4. Before considering a supported provider, verify power interruption and filesystem
   barriers on the target hardware and exercise migration, backup, restore and
   sustained workloads larger than the configured cache.
