<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Experimental block storage: implementation and measurements

> This is the original experiment. The [follow-up measurements](ordered-tree-and-blocks.md)
> cover shared flushes, offline compaction and the new OrderedTree provider. The
> limitations and performance numbers below describe the earlier build.

The new `InterfaceDB.Storage.Blocks` project is an opt-in, non-packaged storage
experiment. Small-record reads and batch loading show useful gains in this fixture.
Concurrent durable inserts are substantially slower than SegmentCore and Atlas, and
the experiment does not yet have their production maintenance features. It should
not replace either provider in an application.

The work follows Ernie's request to build an independent storage layer, learn through
correctness and performance iterations, and compare only with InterfaceDB's existing
SegmentCore and Atlas providers. No SQL engine or InterSystems installation was used.
Existing registrations, stored formats, durability defaults and read semantics remain
unchanged. This is not a new NuGet release.

## What was implemented

The [provider](../src/InterfaceDB.Storage.Blocks/README.md) implements the existing
record-session abstractions and a keyed `AddBlockRepository<T>` registration. The
composition root supplies an `IStorageSessionFactory<BlockStoreOptions,IBlockStore>`.
Envelope operations use the existing `EmbeddedRepository<T,TRecord>` implementation,
so the experiment retains committed-copy reads, revision conflicts, live indexes,
serializer selection, context-aware encryption and disposable notifications.

The physical format groups each atomic batch into immutable, checksummed, fixed-size
pages. A resident key directory points to encoded payloads. A bounded LRU caches encoded
pages separately from object caching. Sorted bulk reads reuse the current page within
their window, even when the retained page cache is disabled. Domain envelope bytes are
not reinterpreted or transcoded by the engine.

There is one commit gate and one file durability barrier for a block group. Admission
and cancellation are checked before submission; a submission or barrier failure makes
the session unavailable until explicit reopen. Complete corruption fails closed. Only
structurally incomplete final groups are truncated. Scan reservations are released
before yielding, preserving the ability to save during enumeration.

This is an append-only block-group prototype with an in-memory primary directory. It
is **not** an on-disk B-tree, a column store, a new object serializer or a compatible
implementation of InterSystems globals. No InterSystems binaries were inspected.

## Measurements

Measured on 25 December 2026, Windows 10 build 19045 x64, .NET 10.0.14 / SDK 10.0.403,
AMD Ryzen 9 3950X (16 cores, 32 logical processors), Samsung 980 PRO NVMe storage.
Public checkout base: `832cfdd7851b7eff4902b5e95f6f7391ab805fe1`, plus this working-tree
experiment. Source hashes are kept with the [raw evidence](benchmarks/block-storage/).

Each variant has 10,000 records with four fields, including a 128-byte binary value.
All providers use the same interface, concrete type, identity strategy and MessagePack
envelope serializer through the **local typed repository**. The user's storage-only
request intentionally excludes TCP, authentication and other database products.
Encryption and Protobuf are correctness scenarios, not these timing scenarios.

All providers use **ExplicitFlush**, 256-record write batches, enabled live search
indexes and no background maintenance or persistent search-index catalog. This
equalizes the requested flush method, not measured physical power-loss safety. It
does not change any shipped default. OS caches were not cleared. This dataset fits
the block-cache budget; warm page-cache wins must not be generalized to larger data.

The harness first ran a 128-record smoke fixture for all eight variants. Each 10k
variant then ran an independent small warmup, one seeded dataset, reopen/index
reconstruction, read warmups and five measured read samples. The table reports the
median of those five samples, not medians of independent process campaigns. It keeps
all outliers and allocation samples. Creation and full-object validation are outside
the timed calls. File lengths are logical bytes. Reopen includes primary recovery and
rebuilding the live secondary indexes, not a cold-disk measurement.

The tables use [the final-source confirmation run](benchmarks/block-storage/final-10000.json).
The [initial run](benchmarks/block-storage/baseline-10000.json),
[first refined run](benchmarks/block-storage/refined-10000.json) and
[128-record smoke fixture](benchmarks/block-storage/baseline-128.json) are also retained.
There were three 10k passes per variant in total: the first implementation, its
read-window refinement, and a final confirmation after correctness hardening. No test
campaign ran concurrently with the timing passes.

### Refined implementation: MetadataOnly object cache

All times below are milliseconds. Point reads are **256 complete-object reads in total**;
the range and ordinal prefix each return 1,000 objects, and the scan returns 10,000.
The two cached block variants each have an 8 MiB encoded-page budget.

| Provider | Bulk insert 10k | Reopen + indexes | Point reads, 256 | Range, 1k | Prefix, 1k | Scan, 10k | File size after mutations |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| SegmentCore | 373.64 | 375.16 | 2.95 | 2.88 | 3.08 | 30.70 | 8.14 MiB |
| Atlas | 432.21 | 392.40 | 3.23 | 3.23 | 5.20 | 33.91 | 8.41 MiB |
| Blocks 16 KiB, no retained page cache | 303.45 | 116.66 | 7.08 | 2.27 | 10.85 | 27.79 | 7.67 MiB |
| Blocks 16 KiB, cached | 258.98 | 107.53 | 0.82 | 1.99 | 1.79 | 20.59 | 7.67 MiB |
| Blocks 4 KiB, cached | 221.59 | 93.88 | 0.42 | 1.49 | 1.55 | 18.30 | 4.51 MiB |

The 4 KiB candidate improved this run's range by about 48% versus SegmentCore and
54% versus Atlas, and its full scan by about 40% and 46%. Bulk insert elapsed time
was about 41% and 49% lower. These are workload-specific observations, not a general
provider ranking. The earlier refined run had a slightly slower 16 KiB cached range
than SegmentCore; timings varied between runs. The uncached point/prefix paths lost
to both existing engines in each run.

### StrongObject is a different trade-off

All three still return independent committed copies. StrongObject does not allow
unsaved edits to enter another caller's read or search result.

| Provider | Point reads, 256 | Range, 1k | Prefix, 1k | Scan, 10k |
| --- | ---: | ---: | ---: | ---: |
| SegmentCore | 0.41 | 0.63 | 3.21 | 19.97 |
| Atlas | 0.33 | 0.65 | 0.57 | 17.46 |
| Blocks 16 KiB, cached | 0.35 | 0.94 | 0.89 | 10.26 |

Blocks did not improve the point-read advantage already provided by object caching,
and its indexed range was about 1.4–1.5 times slower. Its full scan was faster in this
fixture. Some read samples had substantial GC/scheduling spread, especially prefix
searches. Consult the minimum, maximum and individual samples rather than interpreting
a noisy median as a stable algorithmic advantage.

The prototype currently caps indexed materialization windows at 256 keys, whereas
the existing providers can expand eligible small-record windows further. Matching
that control is a useful next isolated experiment; it is not yet a measured fix.

### Single mutations and concurrent writers

These figures are average elapsed **milliseconds per item** over 64 operations, not
five-sample medians. Lookups for the update/delete candidates are outside the timer.
The concurrent column is elapsed time divided by 64 inserts from eight writers; it
is not individual request latency.

| Provider, MetadataOnly | Single insert | Update | Delete | Eight-writer inserts, ms/item |
| --- | ---: | ---: | ---: | ---: |
| SegmentCore | 3.44 | 3.26 | 3.17 | 1.06 |
| Atlas | 3.47 | 3.14 | 5.80 | 0.77 |
| Blocks 16 KiB, no page cache | 3.28 | 3.03 | 3.01 | 3.04 |
| Blocks 16 KiB, cached | 3.23 | 3.00 | 3.21 | 3.06 |
| Blocks 4 KiB, cached | 3.54 | 3.00 | 3.00 | 3.02 |

Most single durable operations are close and dominated by the requested barriers.
Atlas's final delete average was an outlier at 5.80 ms versus 3.21 ms in the preceding
refined run; this bounded sample does not establish a delete advantage. The
block prototype does not group commits from independent writers, so it gives up
throughput: the 4 KiB candidate took about 2.9 times SegmentCore's elapsed time per
concurrent insert, and 3.9 times Atlas's. This is a reason to keep the existing
providers while investigating the read-side result.

## What the learning loop changed

The initial engine was correct on the first 24 regression cases and the small
comparison fixture, but it reread a whole page for each returned record when its
retained page cache was disabled. The 10k measurements identified that cost directly.

The refinement keeps one immutable page within each physically ordered read window.
It releases that page after the window and never exposes it to callers. It also
bounds staged mutation memory and scan-window bytes before accumulation, gives
definitive admission errors their own exception type, checks a faulted session before
serving a cached object, and reports the Blocks repository type accurately.

| No retained page cache, 16 KiB | First iteration | Refined iteration |
| --- | ---: | ---: |
| Range, 1k objects | 19.45 ms | 2.27 ms |
| Full scan, 10k objects | 189.84 ms | 27.79 ms |
| Range allocations | 17,785,544 B | 1,508,688 B |

A targeted regression test verifies that a 512-record ordered window reads its two
packed pages at most once each, with **zero** retained-cache bytes. This supports
the explanation for the speedup. The initial cached results also include runs that
were faster than the refined cached results: no claim is made that every changed
measurement improved. Both raw runs remain available.

The retained page cache has a real memory cost, and 16 KiB single-record commits have
more padding. Neither compact output nor lower allocation is an excuse to change
encryption context, conflict protection, transaction visibility or copy isolation.

## Correctness and qualification

The provider test suite covers the shared record-session contract at three page sizes,
borrowed/owned buffers, key identity, Unicode, empty and multi-page values, deletions,
rollback, atomic visibility, cancellation and admission, bounded cache/window reuse,
eight concurrent writers, incomplete-tail recovery, complete-corruption rejection and
exclusive ownership. Typed tests cover MessagePack and Protobuf, encrypted envelopes,
MetadataOnly/WeakObject/StrongObject, independent copies, revisions, metadata, indexed
updates, query-and-save, pub/sub disposal, independent named registrations, a second
implementation type, faulted-cache rejection and valid large search results.

The affected regression run plus the final block suite passed **1,551 tests**, with
no failures or skips: core 639, transport 675, repositories 51, selected SegmentCore
tests 92, selected Atlas tests 65, and the full block suite 29. The selection/inventory
checks also passed. This is not the unfiltered release or container acceptance run.

The separate crash fixture forced five Windows process terminations at different
delays. Reopen recovered every acknowledged record and no partial eight-record batch;
all recovered fields matched the expected bytes. Each final benchmark inventory also
reopened with exactly **10,064 complete records**, no duplicates, correct mutations
and positive revisions. This is not power-cut, Linux or mobile qualification.

The final verification summary is stored in [validation.json](benchmarks/block-storage/validation.json).
The exact final crash acknowledgements are in [crash-final.txt](benchmarks/block-storage/crash-final.txt).
Use the [harness instructions](../experiments/BlockStorage/README.md) to reproduce it.

## What is intentionally not provided yet

Blocks is not a drop-in production replacement. It has no compaction, durable primary
checkpoint, backup/restore API, historical editing, automatic version/provider
migration, persistent secondary-index catalog or generic TCP-host registration.
Unsupported requested features fail explicitly instead of being silently downgraded.
The append-only file grows on updates/deletes, and its primary dictionary remains
resident. Existing providers continue to supply their implemented features.

This iteration also did not replace MessagePack, adopt a new positional domain schema,
add field projections, relax flushing, share mutable cached objects or change access
policies. Those would be separate designs and tests, not incidental performance fixes.

## Next experiments and decisions

1. **Separate caching from the engine choice.** Test an equivalently bounded immutable
   page/window cache on the existing provider read abstractions, with correct identity
   across compaction and file generations. If the existing engines can obtain these
   read gains without another format, that may be the better product decision.
2. **Match indexed materialization windows.** Compare 256 versus expanded bounded
   windows with identical copy semantics. Include StrongObject and WeakObject, encrypted
   and Protobuf records. Measure full-object and optional projection work separately.
3. **Expose the costs hidden by a small warm dataset.** Test working sets above the page
   cache, varied object sizes and batch sizes, mixed reads/writes, sustained overwrites,
   eight/sixteen writers and memory/GC pressure. Report file growth, peak memory and
   reopen time alongside latency. Do not infer them from these 10k results.
4. **Prototype shared flushing before recommending Blocks for writes.** Several
   independent atomic groups may share a barrier only when acknowledgement, cancellation,
   order and uncertain outcomes remain correct. The present single gate is a measured
   throughput limitation, not a reason to weaken durability.
5. **Complete engine safety and feature parity before any release.** Design bounded
   compaction/checkpoints, backup and restoration, version/provider migrations and
   controlled recovery. Qualify on Linux as a normal user, Android/iOS and real power-loss
   fixtures. Process termination alone does not establish power-loss durability.
6. **Consider an InterSystems evaluation afterwards.** First check the exact trial
   licence and permitted evaluation/benchmark publication terms. Use our own fixture and
   public APIs to compare documented behaviour, cache sensitivity and storage size.
   Record its flush settings and edition. No reverse engineering or format copying is
   needed to learn from a permitted evaluation, and this report makes no patent-clearance
   claim. Installing a trial remains a separate step.

## Public design references

The conceptual starting points were InterSystems' published descriptions of
[object/global storage](https://docs.intersystems.com/latest/csp/docbook/DocBook.UI.Page.cls?KEY=GGBL_sqlobj),
[encoded lists](https://docs.intersystems.com/latest/csp/docbook/DocBook.UI.Page.cls?KEY=RCOS_flistbuild)
and [physical block storage](https://docs.intersystems.com/latest/csp/docbook/DocBook.UI.Page.cls?KEY=GGBL_structure).
They describe useful principles; they do not establish why this independent prototype
is faster or slower. The observations above come from the checked-in harness and raw
results, not from vendor benchmark claims.
