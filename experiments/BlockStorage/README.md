# Experimental storage comparison

This harness measures local storage in InterfaceDB. It includes SegmentCore, Atlas,
Blocks and OrderedTree. The shared workload goes through `IRepository<IComparisonItem>`.
It uses the same MessagePack serializer, interface, implementation, key identity and
complete-object checks for each provider. There is no external database, TCP session
or authentication in this storage-only experiment.

See the [latest results](../../documentation/ordered-tree-and-blocks.md) and the
[earlier Blocks baseline](../../documentation/block-storage-experiment.md).
The [concurrency comparison](../../documentation/block-concurrency.md) adds File
as the reference for overlapping reads and writes.

## Run on Windows

Use .NET 10 in a dedicated PowerShell session. Keep temporary files under `C:\Temp`.
The process-local environment variables below do not change user or machine settings.
The harness removes the unique database directory after each fixture and leaves the
requested reports. Use a separate directory when preserving an earlier report.

```powershell
$out = 'C:\Temp\InterfaceDB-StorageComparison'
$env:TEMP = $env:TMP = $env:TMPDIR = Join-Path $out 'process'
New-Item -ItemType Directory -Path $env:TEMP -Force | Out-Null

dotnet test tests/InterfaceDB.Storage.Blocks.Tests -c Release
dotnet build experiments/BlockStorage/BlockStorage.Comparison.csproj -c Release
$exe = 'experiments/BlockStorage/bin/Release/net10.0/BlockStorage.Comparison.dll'

dotnet $exe 128 "$out/smoke.json" smoke
dotnet $exe 10000 "$out/comparison.json" measured
dotnet $exe read-windows "$out/read-windows.json"
dotnet $exe locality "$out/locality.json"
dotnet $exe large-values "$out/large-values.json"
dotnet $exe overflow "$out/overflow.json"
dotnet $exe crash-check
dotnet $exe compaction-crash
```

Start with the small fixture. Check its exit code before running the 10k comparison.
Keep other tests and benchmarks idle during timing. Append `blocks` or `tree` as the
fourth comparison argument to select only the relevant variants for development.
The same entry points run on Linux with a private temporary path.

## Titan Community comparison

Use the Release build and scratch directory above. The `titan` command runs just full
Titan and Titan Community through the typed repository. Each report path must be unused.
`full-first` and `community-first` select the creation order. The optional
`control` compares two unrestricted stores. For the complete repeat schedule
use the script below or run a shorter check with the individual commands.

```powershell
$kit = 'documentation/benchmarks/block-storage/titan-community'
& "$kit/Run-Local.ps1" -Program $exe -OutputDirectory $out -IncludeSizeChecks
python "$kit/summarize.py" $out
```

For an individual comparison use a different report path.

```powershell
dotnet $exe titan "$out/titan-quick-smoke.json" smoke 4
if ($LASTEXITCODE) { throw "Titan validation failed" }
dotnet $exe titan "$out/titan-quick-scale.json" scale 4 community-first
if ($LASTEXITCODE) { throw "Titan measurement failed" }
```

The original schedule starts 21 processes. `-IncludeSizeChecks` appends
12 more for the larger block sizes, so 4, 8 and 16 KiB each have six paired
processes and two Full controls at 10,000 records. To extend an existing
series from exactly the same build, specify both `-ContinueExisting` and
`-IncludeSizeChecks`, then rerun the summary script.

Every comparison opens two separate stores. The full schedule uses several
independent processes with both creation orders. It runs one edition at a time, alternates
which goes first for each workload, and rotates workload order. The test measures one
and eight readers, one and four writers, and eight readers with one or four writers.
Mixed readers run until the last writer finishes. The test checks payloads and
revisions during each phase. It also verifies the complete dataset after reopening
both stores. A failed check prevents report creation.

| Mode | Records | Pairs per workload | Key reads per read-only phase | Updates per write phase |
| --- | ---: | ---: | ---: | ---: |
| `smoke` | 600 | 2 | 8,192 | 16 |
| `tune` | 512 | 4 | 262,144 | 128 |
| `verify` | 512 | 10 | 524,288 | 256 |
| `scale` | 10,000 | 6 | 524,288 | 256 |

Each mode performs one additional warm-up per workload and edition. The summary script
uses Python 3.9+ and the standard library. It verifies the results and writes
`comparison.csv` plus `per-process.csv`. Keep each experiment in its own directory
because the script combines compatible `titan-*.json` files by mode, block size
and comparator. Read the [paired results and trade-offs](../../documentation/titan-community.md)
before choosing a profile.

## Typed comparison

Each variant gets its own store and an independent 128-row warmup. The comparison
uses explicit data-file flushing, live indexes, 256-record bulk batches, disabled
persistent search catalogs and disabled background maintenance. The existing
providers use their mutation WAL configurations. The experiment never changes their
application defaults. The OS file cache stays warm. No physical power-loss safety
equivalence is inferred.

- Seed 10,000 four-field objects, each with a 128-byte binary value. Close, reopen
  and rebuild live indexes. Record one elapsed seed total and one reopen time.
- Warm up each read and collect five samples including all outliers. Measure 256
  complete point reads in total, a 1,000-row indexed numeric range, a 1,000-row
  ordinal prefix and a 10,000-row full scan. Query sizes scale with the fixture.
- Time 64 single inserts, 64 updates, 64 deletes and 64 independent inserts from
  eight writers. The mutation statistic is wall time divided by operation count.
  It describes throughput and does not measure individual request latency.
- Check query membership, object fields, byte values and positive revisions.
  Outside the timed regions, require both search plans to report index use.
  Confirm the exact final inventory both before and after another reopen. The
  10k fixture finishes with 10,064 distinct records. File sizes are logical bytes.
- The experimental providers also use a pass-through counter for successful data
  file barriers during concurrent inserts. It excludes other files such as the
  revision clock. The two reference engines do not use this probe. Their null
  counters and zero experimental configuration fields mean inapplicable.

The 19 variants include MetadataOnly, StrongObject and WeakObject. The
`Blocks16K-single-256` and `Blocks16K-shared-256` controls differ only in the maximum
number of queued single puts allowed per flush. Other experimental variants normally
use 32 puts and up to 2,048 eligible indexed keys. Page or leaf retention is 8 MiB
unless the name ends in `no-cache`. The tree charges decoded leaf metadata as well as
encoded bytes. Different engines therefore do not retain exactly the same records.

## Concurrent point reads and updates

Use the build and scratch setup above. Use a fresh output name on each run.

```powershell
dotnet $exe concurrency "$out/concurrency-smoke.json" smoke
dotnet $exe concurrency "$out/concurrency.json" measure
dotnet $exe concurrency "$out/sustained.json" sustained
dotnet $exe concurrency "$out/file-stress.json" file-stress
```

The [concurrency workload](ConcurrencyChecks.cs) compares File with the two
experimental engines. These calls issue real durable saves on local, disposable
stores. A synchronized start releases all workers together. One reader and eight
readers run separately, then four writers alone, eight readers with one writer,
and eight readers with four writers. The order rotates after each round. A mixed
phase runs until the last writer finishes. More successful reads during a mixed
phase mean more work for the runtime, cache and storage device.

| Mode | Providers | Records | Rounds after warmup | Reads per read-only phase | Saves per write phase |
| --- | --- | ---: | ---: | ---: | ---: |
| `smoke` | Seven variants | 128 | 1 | 2,048 | 8 |
| `measure` | Seven variants | 512 | 5 | 2,048 | 32 |
| `sustained` | File, Blocks 8 KiB, OrderedTree 8 KiB | 512 | 5 | 32,768 | 256 |
| `file-stress` | File only | 128 | 20 | — | 256 |

The comparisons split 16 frequently updated keys between the writers. Each change embeds its generation
and fills the entire payload with a matching byte. Every fourth change uses a
20,000-byte payload. The rest use 128 bytes. Readers alternate between the hot
keys and the whole store. They check identity, the complete value and revision
order. Each fixture closes, reopens and checks every record against the last save.

The dedicated File stress run concentrates updates on four keys. It rotates
between eight readers with four writers, eight readers with one writer and
sixteen readers with four writers. It never deletes a key. Any missing result
fails the run. This is useful for reproducing timing-dependent Windows file
replacement races. The deterministic test in
[FileConcurrentDeleteTests](../../InterfaceDb.Tests/FileConcurrentDeleteTests.cs)
forces the same gap without depending on OS timing.

The sustained and File stress runs also check the latest acknowledged revision at read start
and correlate each observed generation with its writer's revision. Each run times
every save and samples one read in 31 per reader. Latencies are individual
repository calls in microseconds. Rates include validation. The result includes
the elapsed time and operation counts for every phase. Use the
[deterministic tests](../../tests/InterfaceDB.Storage.Blocks.Tests/StorageConcurrencyTests.cs)
to check conflicting edits to the same key. Those conflicts are deliberately
excluded from the throughput runs.

## Focused checks

**read-windows** uses 2,048 rows, the same 1,000 matching objects per search,
and six open stores for each object-cache mode. The order of the six variants rotates
and reverses. Each gets 12 warmups and 36 timed reads. The raw file includes all
samples, the median and nearest-rank p95. GC is enabled. Weak references can expire
between calls. This run controls order better than the sequential 10k pass and has
a different ratio of matches to total rows.

**locality** compares the two experimental engines using raw 256-byte values.
Seed 2,048 keys sequentially or in a deterministic shuffle, update 128 scattered keys
in eight batches, then reopen. Request the same 128 adjacent keys twice, followed by
128 dispersed keys. Count calls and bytes at `ISegmentWindowReader` separately from
elapsed time. These are application reads. OS cache hits are possible. Test zero and
64 KiB cache budgets. Validate every byte, close, compact, reopen, repeat the adjacent
read, and verify all records again. The fixture also records total application
reads, bytes read and allocated bytes during compaction, including verification.
The initial tree iteration used greedy splitting.
The current tree splits internal insertions more evenly.

**large-values** writes 64 independent 128 KiB values as four explicit batches with
8 KiB pages or leaves and zero retention. It measures process-wide allocated bytes
and elapsed time for write, raw recovery and a multi-read returning all 8 MiB.
One warmup precedes three samples. Data creation and byte verification are outside
the measurements. Total allocation does not measure peak resident memory.

**overflow** repeats the large-values procedure for sizes on either side of the
2 KiB inline threshold, the 16 KiB small read cutoff and the 64 KiB recovery buffer
(including 12 bytes of node overhead). It also records 4 KiB, 32 KiB and 128 KiB
controls. File calls and bytes are counted by the same reader used for locality.

**crash-check** starts a fresh child process for each engine, operation mode and
delay. One mode writes atomic groups of eight 32 KiB records. The other runs eight
independent writers. The parent terminates its own child at five delays, drains the
acknowledgement pipe, reopens the store, checks all reported successes, verifies
every recovered byte and rejects partial explicit batches. A committed record can
survive without an acknowledgement reaching the parent. There are 20 terminations
per OS run.

**compaction-crash** terminates a child during the first copy batch, after
verification immediately before replacement and after durable replacement before
returning success. It checks the original header, the exact prior image or smaller
replacement, 23 live records at their latest revisions, one deleted record and a
new write after reopen. Candidates from an interrupted copy remain ignored. These
six terminations per OS complement the ordinary write checks. Neither test simulates
a physical power failure.
