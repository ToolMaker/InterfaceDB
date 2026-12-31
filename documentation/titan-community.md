# Titan Community and Full

Titan is the experimental Blocks engine. `TitanEdition.Community` is an opt-in
way to test a throughput limit. `TitanEdition.Full` is the unrestricted reference
being evaluated for a commercial offering. The code does not enforce a license.
There is no new package, entitlement, migration or change to the default engine.
Both choices use the same on-disk format. SegmentCore, Atlas, File and OrderedTree
remain available as before.

## Register a local repository

Use the [Blocks setup guide](../src/InterfaceDB.Storage.Blocks/README.md) for
the project reference, contract and durable policy requirements. Choose the
edition at the composition root. Inject `IRepository<T>` in the application.

```csharp
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories;

services.AddTitanRepository<IMyContract>(
    contractConfig,
    edition: TitanEdition.Community,
    options: new BlockStoreOptions { BlockSize = 4 * 1024 },
    storagePolicy: policy,
    runtimeTypeAllowlist: new(typeof(MyContractImplementation)));
```

`AddTitanRepository` uses its edition argument, which defaults to Full. An explicit
argument takes priority over the edition on the options record. Existing
`AddBlockRepository` registrations continue to use their supplied options.
For a session factory you can pass `settings.ForEdition(TitanEdition.Community)`.
The returned value preserves the other settings.

Each store owns its budget. Two databases in the same process are independent.
To change the edition, close the current session and reopen the same directory
with the same block size, contract, keys, serializer and encryption configuration.
A different block size would require a new store. Do not open a second writer.
The comparison uses 4 KiB for its TCP runs. The existing block-size default is
16 KiB.

## Host opaque records on TCP

Select the edition in the host. Clients do not select an edition or need a
special serializer. The following is composition-root code with existing
`directory`, `limits` and `cancellationToken` values.

```csharp
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Repositories;

var settings = new BlockStoreOptions
{
    Edition = TitanEdition.Community,
    BlockSize = 4096,
    MaximumRecordBytes = 16 * 1024 * 1024
};

var factory = new BlockStoreFactory();
await using var data = await JournaledEncodedEnvelopeStore<BlockRecord, long>
    .OpenAsync(factory.Journal, directory, settings, limits,
        cancellationToken: cancellationToken);
```

Supply `data` as the encoded store to the existing TCP registration and keep it
alive for the entire host lifetime. The host still configures authentication,
authorization, TLS, the versioned contract, search and transport limits. Dispose
the host before disposing the store. Set the record and batch limits high enough
for a record plus retained change history. The example uses the test fixture value.
Validate the limits against your own retention and record sizes. The transport frame limit still applies independently.

The reusable host component takes an `IStorageSessionFactory` for an
`IDurableWindowedJournal<TRecord,TCheckpoint>`. It owns the session exclusively.
The engine supplies bounded reads, a key inventory, a durable batch and a
checkpoint. The adapter stages the record and journal in the same transaction.
It forwards the stored payload bytes without decoding a domain object. Typed
search, policy validation and decoding the journal can still require work.
The existing SegmentCore entry point delegates to the same component.

Each provider distinguishes a confirmed pre-write capacity rejection from an
uncertain outcome. An I/O failure after submission must not be treated as a safe
retry. Reopening checks the last complete group. No request is reported saved
before its durability barrier. The TCP adapter serializes access to this journal.
Do not project local shared-flush scaling onto that adapter.

## What the admission policy changes

Community deliberately delays new work. A busy store alternates admitting work
and resting. The purpose is to measure the consequences of targeting roughly
half the throughput for a single busy caller as well as concurrent callers.

- One monotonic clock per store starts a window of about 15.6 ms on demand.
  The first work after a sufficiently long idle interval runs immediately.
- At the boundary, new writes wait. Already admitted writes can finish as a
  group. Reads can still see the previous committed version during a flush.
  Readers and writers then share a single asynchronous timer. There is no
  polling loop or busy wait.
- The requested wait is 90% of the active interval, including bounded drain time.
  The remaining allowance covers scheduler and admission overhead. Actual wake
  time adjusts the next window within fixed bounds. A suspended app cannot
  accumulate unbounded credit.
- Waiting precedes the physical read slot, put queue or writer semaphore.
  A waiting TCP call can still occupy the outer request gate. Long waits can
  increase tail latency or consume an existing request timeout.
- Cancellation stops a waiting caller independently. Disposal releases waiters,
  which recheck lifetime before I/O. A scan keeps its original snapshot across
  windows. Explicit transactions keep their original atomic boundary.

The same cache, parallel read limit, shared flush setting, record limits,
conflict checks, encryption and transaction rules apply to both profiles.
No extra disk writes are deliberately introduced. Timing can change which
independent writes are combined. `IBlockStore.Statistics.Admission` records
completed pauses, deferred calls and total elapsed pause time for that store.
Full has no admission timer.

This is a limit on scheduling physical work. It cannot guarantee that a query,
an individual call or every workload takes twice as long. Already admitted
batches can finish, object-cache hits can avoid physical work and long operations
may span more than one window. A process can reopen with Full. An enforceable
edition boundary would require a separate distribution decision.

## Measurements on 26 December 2026

These results are from a Release build of the working tree based on `37edcc0`.
The local tests ran on Windows 10 with .NET 10.0.14 and a Ryzen 9 3950X.
The main comparison used 10,000 records, 4 KiB blocks, an 8 MiB encoded page
cache, eight read slots, shared flushes of up to 32 puts, and metadata-only
object caching. The [driver](../experiments/BlockStorage/README.md) explains
how to run it. The [measured files](benchmarks/block-storage/titan-community/)
include [aggregate results](benchmarks/block-storage/titan-community/comparison.csv)
and [individual process results](benchmarks/block-storage/titan-community/per-process.csv).

### Direct repository performance

Throughput is measured in operations per second. P95 is the median of the
within-phase 95th percentiles and uses milliseconds. R and W mean readers
and writers. Each mixed row measures one side of the same test.

| Operation | Full/s | Community/s | Paired share | Pairs at 45–55% | Full P95 ms | Community P95 ms |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1R reads | 533,879 | 263,791 | 49.9% | 35/36 | 0.0026 | 0.0028 |
| 8R reads | 1,293,011 | 616,524 | 52.2% | 18/36 | 0.0097 | 0.0103 |
| 1W writes | 316 | 165 | 51.9% | 35/36 | 3.2149 | 18.8418 |
| 4W writes | 627 | 321 | 51.2% | 35/36 | 6.5688 | 27.7560 |
| 8R1W reads | 912,816 | 419,956 | 48.7% | 23/36 | 0.0144 | 0.0144 |
| 8R1W writes | 303 | 154 | 50.8% | 36/36 | 3.6889 | 19.2843 |
| 8R4W reads | 906,514 | 416,558 | 48.6% | 23/36 | 0.0147 | 0.0150 |
| 8R4W writes | 600 | 303 | 50.3% | 36/36 | 7.2870 | 27.2196 |

Six independent process runs each contributed six pairs per scenario. The order
of execution alternated. The paired share is the median of the individual
Community/Full percentages. Dividing the two displayed medians can give a
different value. The 45–55% band is a reporting choice. No measurement was
removed for falling outside it.

Individual read phases checked every returned version and timed one in 31
operations. Each write phase timed 256 durable updates. Mixed phases continued
reading until the writers finished. Each process compared all records after a
reopen. Read timings for fast operations can miss occasional timer waits, so
look at completed work per second as well as P95.

### Sensitivity to block size

Values below are paired percentages for 10,000 records. Each block size
has 36 pairs, including the additional runs at 8 and 16 KiB. This checks the split under different settings.
It does not select a new default block size.

| Blocks | 1 reader | 8 readers | 1 writer | 4 writers |
| :--- | ---: | ---: | ---: | ---: |
| 4 KiB | 49.9% | 52.2% | 51.9% | 51.2% |
| 8 KiB | 49.8% | 56.0% | 52.0% | 51.2% |
| 16 KiB | 50.3% | 49.9% | 52.2% | 51.0% |

The first 21 processes put the eight-reader share at 63.1% for 8 KiB and
44.5% for 16 KiB. Twelve additional processes balanced the number of runs
at 10,000 records, retaining all earlier results. See the
[initial comparison](benchmarks/block-storage/titan-community/initial-comparison.csv).

Two controls at 4 KiB ran separate unrestricted stores. With eight readers the second
store delivered a median of 102.4% of the first, with individual ratios between
85.5% and 122.7%. The control gives a sense of the background variation
between runs.

The first resource-only trial reduced read slots, cache size and puts per flush.
At 8 KiB, the single-reader and single-writer ratios were 100.3% and 99.7%.
The ratios for eight readers and four writers were 50.6% and 51.1%, but the
four-writer case appended about 41% more bytes. The final prototype keeps the
original resource settings.

### Service performance

The [TCP and SQL data](benchmarks/block-storage/titan-community/service/) cover
four passes with fresh data, six SQL access paths and four native Titan profiles.
SQL Server bulk copy runs only the 200-insert workload. Each client and server
had four CPUs and 2,100 MiB on one Docker Desktop bridge. Native Titan used TLS,
a password account, bounded read scheduling and one data scope. The record store
and change journal used 4 KiB Titan blocks. Accounts and persisted search
checkpoints used SegmentCore. The SQL drivers used encrypted connections.
SQLite ran behind an HTTPS gateway. No internet connection time is measured.

Rates below are completed client calls per second. Each range returns 948
records. A write updates one existing record. The final column combines 32
readers with 16 writers. One in eight reads is a range. The middle two
mixed workloads and individual pass results are in the CSV files. MP means
MessagePack and PB means Protocol Buffers on the same TCP transport.

| Client | 1R | 8R | 1R range | 8R range | 1W | 8W | 32R + 16W |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Titan Full MP | 1,759 | 11,474 | 232 | 663 | 107 | 100 | 518 |
| Titan Community MP | 1,130 | 6,697 | 124 | 401 | 55 | 53 | 272 |
| Titan Full PB | 1,864 | 10,492 | 263 | 697 | 105 | 102 | 492 |
| Titan Community PB | 1,107 | 6,091 | 129 | 413 | 53 | 54 | 254 |
| SQL Server ADO.NET | 2,303 | 15,411 | 378 | 1,755 | 128 | 424 | 3,264 |
| SQL Server Dapper | 2,140 | 14,975 | 429 | 1,871 | 126 | 566 | 4,338 |
| PostgreSQL | 2,937 | 22,881 | 357 | 2,022 | 267 | 1,186 | 8,472 |
| MySQL | 3,590 | 30,205 | 430 | 1,244 | 69 | 271 | 2,365 |
| SQLite HTTPS | 1,999 | 19,817 | 226 | 1,423 | 134 | 110 | 420 |
| SQLite Dapper HTTPS | 2,154 | 19,634 | 273 | 1,209 | 134 | 114 | 384 |

With Full MP, moving from one writer to eight changed the median server
admission time from 0.026 to 67.6 ms. The commit command changed from
6.92 to 6.99 ms. Admission includes authorization and waiting for a
shared data scope. Reuse of an authenticated connection still requires
admission. The two medians do not add up to total client latency.

### Read duration and the cost of pauses

The original 2,048 single-client and 8,192 multi-client lookups can be
sensitive to startup effects. A separate four-pass native check increased
the key counts to 32,768 and 65,536, and range counts to 1,024 and 3,072.
Both sets of results are retained. The shares below use matched rates before
rounding. P99 is in milliseconds and comes from the longer test.

| Test | Short share | Long share | Full/s | Community/s | Full P99 | Community P99 |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: |
| MP 1R | 64.2% | 52.9% | 2,704 | 1,425 | 0.608 | 15.8 |
| MP 8R | 57.1% | 53.0% | 13,031 | 7,023 | 1.64 | 17.2 |
| MP 1R-range | 53.0% | 52.4% | 317 | 171 | 4.98 | 21.9 |
| MP 8R-range | 58.7% | 51.2% | 789 | 417 | 16.6 | 32.7 |
| PB 1R | 60.2% | 53.3% | 2,649 | 1,414 | 0.621 | 16.3 |
| PB 8R | 59.0% | 56.6% | 13,002 | 7,271 | 1.61 | 17.0 |
| PB 1R-range | 49.6% | 50.9% | 355 | 183 | 4.27 | 21.2 |
| PB 8R-range | 57.2% | 51.7% | 825 | 420 | 16.7 | 32.5 |

The matched single-reader and eight-reader ratios on one warmed Community
store, with its admission clock running versus held still, were
51.0% and 50.7%. That clock check separates scheduling from differences
between two open stores. It is excluded from the Full figures.

With one local writer, P95 rose from 3.21 to
18.8 ms. One process can make many quick reads between
pauses. This can produce a low median even when sustained throughput falls.
Check [calls with a gap](benchmarks/block-storage/titan-community/service/idle-gaps.csv)
for the effect of interactive request timing. At a requested 27 ms gap,
126 of 128 Community reads waited, compared with zero at a 50 ms gap.
A low average request rate alone does not guarantee low latency.

### Validation and decision

The four primary passes covered 815,160 timed calls including the extra
edit and query checks. Concurrent trials verified expected results after
server restart. A separate Windows experiment interrupted 60 disposable
writers across the three block sizes. Every acknowledged record survived
reopening in the other edition. All recovered payloads and complete groups
matched. Each store accepted a new write and reopened in its original edition.
These checks do not cover a physical power cut.

The results support an opt-in experiment. Time-based admission adds latency
to otherwise valid work. It does not establish a universal ratio across block
sizes, hardware, store count, network paths or cache states. Keep Full as
the default. Investigate shared-scope waits before drawing conclusions about
the underlying engine from concurrent TCP throughput. The measurements do
not justify retiring SegmentCore or Atlas.
