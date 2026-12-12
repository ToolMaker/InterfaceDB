# Full repository comparison with SQL

The `--sql-comparison` runner measures FileSystem, SegmentCore, SQLite through
Microsoft.Data.Sqlite and Dapper, and optionally Atlas and the configured SQL Server.
It uses `IProductionGateStore` adapters and registration delegates for the providers.

```powershell
dotnet build StorageBenchmarks.Transactions -c Release
dotnet run --no-build -c Release --project StorageBenchmarks.Transactions -- --sql-comparison --records=64 --iterations=3 --mutation-limit=16 --include-sqlserver --output=artifacts/sql-smoke.json
dotnet run --no-build -c Release --project StorageBenchmarks.Transactions -- --sql-comparison --records=10000 --iterations=50 --cache=MetadataOnly --mutation-limit=1000 --include-sqlserver --output=artifacts/sql-current.json
```

For the [December comparison](../../documentation/performance-sql-20261212.md)
add `--include-atlas --measure-snapshot --read-probes --compare-ordinal-strings --warmup-ms=6500`
to the large run and use `--iterations=65`. Use a different output path for
each run. `--skip-file` and `--skip-segment` can isolate individual providers.

SQL Server uses `Benchmarks:SqlServer:ConnectionString` and creates and drops only
its own randomly named benchmark table. Its database must already exist. The
runner rejects enabled delayed durability. Add `--include-sqlserver-dapper` together
with `--include-sqlserver` to run a second SQL Server adapter using Dapper.
The direct reader builds a list of complete `GateRecord` objects. Dapper maps the
same six fields with `QueryAsync<GateRecord>`. Both count and checksum the objects
inside the timer. They share the schema, indexes, parameter sizes and pooling
strategy. Each uses a separate benchmark table. Omit both switches to run the
embedded engines only. Use a dedicated database because the reopen measurement
clears the test connection pool.

## Measurements and assertions

- Independent durable inserts, six complete-object query shapes, exact existence,
  indexed-field updates, deletes, and provider-specific initialization/reopen.
- Every query consumes all six fields and verifies both count and checksum.
  Every mutation checks its result. Full field-by-field snapshots are checked
  after seeding, reopening, updating, reopening the updated store, and finally
  deleting/reopening. A captured existence probe must become false after deletion.
- `--warmup-ms` exercises all selected regular query shapes for at least the
  requested time per store before the timed reads. Each shape also has five
  warmups and configurable measured iterations. Existence has sixteen
  warmups and 2,000 measurements. Updates have one warmup and up to 1,000
  evenly spaced distinct keys by default. The first timed update changes the
  warmup value again.
- `--read-probes` measures a prepared physical-key read on InterfaceDB and
  an exact query on the SQL adapters. `--measure-snapshot` times up to ten
  complete snapshot reads including dictionary construction and verification.
- Raw timing samples, process-wide allocations, assembly hashes, runtime,
  engine versions, SQLite query plans and SQL Server delayed-durability status
  are saved in JSON. An exception fails the run.
- Allocation counters measure managed allocations in the benchmark process.
  They do not measure retained memory, SQLite native memory, or SQL Server's
  separate process; they cannot establish an overall memory-efficiency ranking.
- The fixed `GateRecord` fixture has short text fields, unlike the separate
  512-byte repository review fixture. Absolute times from those fixtures are
  not interchangeable.

## Configuration and comparison boundaries

File uses its durable per-object publication protocol. SegmentCore uses four
stripes. Both SegmentCore and Atlas use the mutation WAL, explicit flush by
default in this runner, and disabled background maintenance. The repositories
retain revision checks and index maintenance. Notifications, file watchers
and telemetry are disabled for this benchmark. SQLite uses WAL and synchronous
FULL; the adapters retain open connections between calls. SQL Server obtains a
pooled connection per call. No operating-system cache eviction is performed.

SQL has an Id primary key and Age, Role+Age, and Name indexes. SQLite's fixed
prefix predicate uses case-sensitive `GLOB`, and the runner verifies that its
range and prefix queries use the intended indexes. The older production gate
retains its original index/query settings; the new options are opt-in to this
runner. Historical SQL results therefore are not a controlled code-only baseline.

InterfaceDB also has dedicated suffix/contains search indexes. These SQL
controls use ordinary B-tree indexes, without full-text/trigram or reversed-text
indexes. Suffix/substring comparisons consequently include a difference in
index capabilities. The generated fixture is ASCII; this does not establish
equivalent Unicode/collation semantics.

The inherited prefix/suffix workloads call the one-argument `StartsWith` and
`EndsWith` methods. Those are culture-sensitive. This fixture allows a linear
scan of stored index values and a recheck of the candidate objects. The ordinal
radix indexes require explicit `StringComparison.Ordinal`. Keep both variants
separate when comparing history.

```powershell
dotnet run --no-build -c Release --project StorageBenchmarks.Transactions -- --sql-comparison --records=10000 --iterations=50 --cache=MetadataOnly --only-interfacedb --queries-only --compare-ordinal-strings --output=artifacts/sql-ordinal-probe.json
```

This probe measures the default and ordinal predicates on the same fresh-object
dataset, records their `ExplainSearch` plans, verifies counts/checksums for each,
and reopens to check the dataset again. Repeat in separate processes and reverse
engine order with `--reverse`. Use ordinal comparison when those are the intended
application semantics; changing it is not a transparent linguistic optimization.

MetadataOnly is the fresh-object comparison. StrongObject retains committed
values and the built-in repositories return detached read copies. WeakObject
is opportunistic. No collections or pinning are forced by default. Report it
separately and record use of `--retain-cache-objects` if selected. Validation
snapshots and reopen can populate caches.

The update adapter locates the InterfaceDB entity and then saves it with revision
protection. SQL executes UPDATE by primary key; it does not emulate InterfaceDB's
application revision token. Deletion similarly includes InterfaceDB entity
lookup. These are application adapter costs, not identical low-level work.
Existence resolves the InterfaceDB object's envelope before timing and measures
key membership on every engine, not payload integrity.

Repository startup includes recovery and index initialization; relational reopen
opens connections without rebuilding their indexes. Do not rank these as
equivalent startup operations. Neither is a per-query charge.

## Grouped work

Use `--concurrent-readers=4` for a second timed series of four queued, identical
queries on a shared store. Each sample includes scheduling and completion of all
four queries. The runner verifies each result independently.

Use either `--insert-batch=100` or `--concurrent-writers=4` for an **insert-only**
run. The group size must divide the record count. The maximums are 256 rows
per batch and 32 simultaneous inserts. Three warm-up groups remain in the store
under distinct keys. The runner checks every row before and after reopen and
verifies a range query including the warm-up keys. A batch uses `SaveManyAsync`,
a SQLite transaction or a SQL Server multi-row insert. File retains its own
publication guarantees. The concurrent variant queues individual inserts and
awaits all of them before starting the next group. Each sample is elapsed
time for the **whole group**. Report rows per second from total rows divided by
total measured time.

For read comparisons with larger fixtures, `--seed-batch=200` changes only
how the initial dataset is loaded. The seed measurement is per group. Select a
size of at most 256 that divides the number of records and do not combine it
with an insert-only mode. `--key-prefixes=8` changes the first three characters
of each ID from the single `row` prefix to eight equal-length prefixes in
round-robin order, leaving the other five fields unchanged. The default of one
preserves the original IDs. Use both layouts on each build and keep these
results separate from the single-insert comparison. The default Atlas partition
router uses the first three UTF-8 bytes.

## Comparing envelope serializers

Add `--compare-serializers` to run MessagePack and Protobuf on every selected
InterfaceDB provider. File appears as `InterfaceDB`, SegmentCore as `InterfaceDB SegmentCore`
and Atlas as `InterfaceDB Atlas`. The Protobuf rows add the word `Protobuf`.
Each format gets its own directory and a keyed serializer registration. Both
formats use the same six-field contract, indexes, cache and durability setting
within each provider. SQL runs once per adapter. Use `--protobuf` alone to isolate
Protobuf. The default is MessagePack. Repeat with a new output path and
`--reverse` to expose engine-order effects.

The [December serializer study](../../documentation/serializer-performance-20261212.md)
uses both SQL Server adapters, SQLite, SegmentCore and Atlas in the main run.

```powershell
dotnet run --no-build -c Release --project StorageBenchmarks.Transactions -- --sql-comparison --compare-serializers --skip-file --include-atlas --records=10000 --iterations=60 --mutation-limit=200 --seed-batch=200 --key-prefixes=8 --warmup-ms=4800 --cache=MetadataOnly --measure-snapshot --read-probes --segment-durability=WriteThrough --include-sqlserver --include-sqlserver-dapper --output=artifacts/sql-serializers.json
dotnet run --no-build -c Release --project StorageBenchmarks.Transactions -- --serializer-comparison --codec-only --records=9984 --iterations=600 --codec-warmup-ms=3000 --output=artifacts/codecs.json
```

`--codec-only` measures encode, decode and revision inspection for batches of
128 envelopes, without disk or network traffic. It also reports mean bytes and
a SHA-256 digest over length-prefixed payloads. Compare digests within a format
and fixture. Use `--text-bytes=4096 --records=1024` for larger content. That option
replaces the content field with ASCII text. The limit is 64 MiB of test content.
The codec timer reports microseconds per batch. Divide by 128 for a per-row cost.

For storage experiments, `--read-gap-bytes` and `--read-window-bytes` set the
maximum gap and window for SegmentCore and Atlas. Defaults are 65,536 and
4,194,304 bytes. A zero gap prevents reading across unused space. Set
`--primary-index=Automatic`, `Paged` or `Resident` to select the SegmentCore
primary index. JSON includes the runtime GC mode, requested heap count if set,
collection counts, and peak process working set across the whole run. Keep
the runtime and settings equal on each side of code comparisons.

Use `--serializer-comparison --iterations=500 --output=artifacts/codec-tcp.json`
to measure envelope encoding, decoding, payload size, and direct point/page reads
with and without loopback TCP. Repeat with a new output path and `--reverse`.
This runs over the existing mutual TLS TCP transport on an established session;
it measures neither connection setup nor an HTTP/2 gRPC endpoint. The TCP host
passes stored bytes through, and the timed typed read decodes once at the client.
The runner verifies bytes and every entity field before timing, and emits raw
samples plus p50, p95, and process-wide allocations.

Select `--records=9984` (a multiple of the 128-row page) and `--measure-puts`
for verified durable replacements. The trusted raw adapter enumerates physical
keys. The host can use the bounded shared key index for shared-only enumeration.
This distinction matters when comparing local and TCP page timings.

Use `--typed-tcp-comparison --records=10000 --iterations=15 --output=artifacts/typed.json`
for the public typed repository. This separate workload includes session
admission over TLS with a signed JWT, subject isolation, full typed queries,
a revision-checked save and incremental reads. It verifies full initial and
final snapshots. Add `--protobuf` to run that same typed workload using the
Protobuf envelope. The default is MessagePack. This changes the registered
serializer and its compatibility identifier. TCP keeps its normal command
framing. An established encoded session does different work.

On Windows set `TEMP` and `TMP` for the benchmark process to a task-specific
folder under `C:\Temp`. Reports need a separate path so they survive scratch
cleanup. Use the dedicated benchmark database for SQL Server.

## Repeated before/current runs

### Isolating the SegmentCore flush strategy

`--segment-durability=ExplicitFlush` (runner default) or `WriteThrough` changes
the benchmark commit barrier for SegmentCore and for Atlas when included.
The report records the chosen strategy. Product defaults stay unchanged.
`--skip-file` omits File from this specific experiment; it leaves the SQLite and
optional SQL Server controls intact. Run the same frozen binaries for both modes:

```powershell
./Scripts/Measure-RepositoryFlushModes.ps1 -BinaryDirectory current-bin -OutputDirectory artifacts/flush-modes -IncludeSqlServer
```

This runs three processes per mode, alternates the mode order, and reverses engine
order in the second round. All full-object, update/delete and reopen assertions
remain enabled. Run it without concurrent builds or tests. A latency advantage
does not establish equivalent behavior under a physical power cut or authorize
changing the product's default durability strategy.

### Profiling a single query shape

`--query-kind=Range` selects just the range query. Combine it with
`--queries-only --only-interfacedb --skip-file` to profile SegmentCore returning
complete fresh objects:

```powershell
dotnet-trace collect --profile dotnet-sampled-thread-time --format Speedscope --output artifacts/range.nettrace -- dotnet current-bin/StorageBenchmarks.Transactions.dll --sql-comparison --records=10000 --iterations=2000 --cache=MetadataOnly --only-interfacedb --skip-file --queries-only --query-kind=Range --segment-durability=WriteThrough --output=artifacts/range.json
```

The process also seeds, initializes and verifies the store; separate those stacks
from the measured query loop when interpreting the trace. The sampled profile
locates hot paths; it does not precisely apportion per-query CPU or I/O latency.
Keep profiled timings separate from unprofiled benchmark results.

### Comparing production builds

Prepare two immutable Release output directories with exactly the same harness
and dependencies and the intended core/provider DLLs. Record how those DLLs
were obtained; a retained development build is not a released NuGet package.

```powershell
./Scripts/Measure-RepositorySql.ps1 -BaselineDirectory before-bin -CurrentDirectory current-bin -OutputDirectory artifacts/sql-comparison -IncludeSqlServer
python Scripts/summarize_repository_sql.py artifacts/sql-comparison --output artifacts/sql-summary.json
```

The script runs three fresh processes for each build and size, alternates build
and size order, and reverses engine order in the second round. The 1,000-record
matrix covers all three cache modes; the 10,000-record matrix covers MetadataOnly.
Run sequentially without competing builds or benchmarks. Ordinary workstation
activity can still affect measurements.

The summary reports medians of per-process p50s and paired directions. Its 10%
descriptive band is not a statistical equivalence test. SQL control timings can
also move between the two labels even though their code is identical; use that
variation when interpreting small changes. Three processes do not establish
production p95/p99 guarantees.

The standalone SegmentCore transaction runner remains a separate storage-core
comparison. It includes batch commits, checkpointing and full-object decoding,
but excludes IRepository and secondary indexes. Do not transfer its rankings
to the full repository.
