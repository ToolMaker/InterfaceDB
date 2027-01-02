<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Full repository comparison with SQL

The `--sql-comparison` runner measures FileSystem, SegmentCore, SQLite through
Microsoft.Data.Sqlite and Dapper, and optionally Atlas, BTDB, VeloxDB Embedded and SQL Server.
It uses `IProductionGateStore` adapters and registration delegates for the providers.

```powershell
dotnet build StorageBenchmarks.Transactions -c Release
dotnet run --no-build -c Release --project StorageBenchmarks.Transactions -- --sql-comparison --records=64 --iterations=3 --mutation-limit=16 --include-sqlserver --output=artifacts/sql-smoke.json
dotnet run --no-build -c Release --project StorageBenchmarks.Transactions -- --sql-comparison --records=10000 --iterations=50 --cache=MetadataOnly --mutation-limit=1000 --include-sqlserver --output=artifacts/sql-current.json
```

### Embedded C# object databases

Use `--include-btdb` and `--include-veloxdb` independently or together. They add rows
to the local comparison. The default selection stays unchanged. These options require
the standard indexes and cannot be combined with `--only-interfacedb` or the native
InterfaceDB TCP runner. They add no dependency to the database packages.

```powershell
dotnet run --no-build -c Release --project StorageBenchmarks.Transactions -- --comparison-self-test
dotnet run --no-build -c Release --project StorageBenchmarks.Transactions -- --sql-comparison --records=10000 --iterations=50 --mutation-limit=1000 --cache=MetadataOnly --include-btdb --include-veloxdb --seed-batch=200 --measure-snapshot --read-probes --compare-ordinal-strings --output=artifacts/sql-object-databases.json
```

| Engine | What the comparison measures |
| --- | --- |
| [BTDB](https://www.nuget.org/packages/BTDB/36.18.1) | On-disk B-tree with durable transactions enabled. A string primary key and five secondary indexes. Snapshot readers and a single writer. |
| [VeloxDB Embedded](https://www.nuget.org/packages/VeloxDB.Embedded/0.6.0) | Memory-resident objects and indexes with persistent logs and snapshots. A unique string hash index supplies the same application key. VeloxDB also maintains an internal numeric ID. |

Each seed batch commits once. Read timing includes obtaining all six application fields,
creating detached records and computing the same checksum. Both engines check their
indexes using live lookups. The reported access paths describe the adapter calls.
A text index alone does not imply a fast suffix or substring search. Culture-sensitive
operations scan. VeloxDB uses a bounded name range for the ordinal prefix only on
the benchmark's fixed-width ASCII names. The self-check compares operation counts
with SegmentCore, exercises a stale final edit in a 200-row transaction, checks rollback
and retries after reopening. It also races two edits against the same revision and
checks that exactly one wins and survives reopening. For conditional edits the
VeloxDB adapter retries at most seven aborted transactions on `Conflict` or
`IndexConflict`. Each retry uses the original expected revisions for the whole
batch. A stale revision fails immediately. Any retry time is part of the call.
Other errors and exhausted retries fail the check. The ordinary local SQL workload
updates by existing key.
Report local measurements separately from network round trips. Reopen checks exercise
normal shutdown. Power-loss recovery requires separate qualification.

For paired build comparisons, `Scripts/Measure-RepositorySql.ps1` accepts
`-IncludeBtdb` and `-IncludeVeloxDb`. Both builds must use identical benchmark
adapters. The summary script checks the selected engines, index evidence and
dependency fingerprints across every paired report.

### Reproducing the earlier SQL comparison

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

## Choosing the work to compare

The switches below apply to the disposable stores created by this benchmark.
They leave application configuration, NuGet packages and storage formats alone.
For a local storage comparison use `--features=none --cache=MetadataOnly`.
Add `--indexes=primary` for the narrowest common index set. Repeat with
`--indexes=standard` to see the cost and benefit of the normal search indexes.
Use `--features=notifications` or a comma-separated list to add a specific
workload. Use `--features=all` for all the applicable switches in this table.

| Switch in `--features` | Work included | Evidence in the JSON |
| --- | --- | --- |
| `none` (default) | No optional workload from this table | All effective flags are false |
| `storage-events` | Physical stored, added and deleted listeners | Counts for each event |
| `notifications` | Local created, changed and deleted subscriptions, including a full-field checksum in the callback | Counts and checksums matched against the fixture after reopening |
| `watchers` | File change monitoring, including the normal debounce interval | Observed changes and watcher errors |
| `maintenance` | SegmentCore and Atlas background maintenance under their normal schedules | Effective switch and, with metrics, observed checkpoint and compaction counts |
| `metrics` | In-process .NET meter listener for completed operations | Operations, drops and export failures |
| `traces` | In-process .NET activity listener at 100% sampling for repository spans, plus TCP spans in the typed TCP run | Spans, drops and export failures |
| `encryption` | AES-GCM envelope protection, with a fresh temporary key per store that survives reopens | Effective configuration, serializer registration validation and full record round trips |

The legacy storage events and the public repository subscriptions are independent.
File watcher echoes can add physical notifications. The runner requires at least
the committed counts in that case, and exact logical counts and checksums in all
cases with repository subscriptions. Local subscriber queues hold 8,192 items.
A failed callback, stopped subscriber, drain timeout, telemetry loss or watcher
error fails the run. A short run can finish before a watcher rescan or scheduled
maintenance. Checkpoint counts can include shutdown. The maintenance switch alone
does not demonstrate steady-state compaction cost. There is no external exporter.

`RequestedFeatures` records the selection. `InterfaceDbConfigurations` records
the effective switches by provider and serializer. For example, a File workload
has no log compactor, and an Atlas workload has no File watcher. An unsupported
explicit request, an unknown feature or a duplicate option fails before setup.
`all` and `none` must each be used alone. The relational controls keep the same
configuration when you add InterfaceDB listeners or encryption.

`--indexes=standard` aligns the six indexed fields across the local providers.
The former comparison used a compound Role and Age index and omitted separate
SQL keys for Content and Revision. Keep those historical results separate. `--indexes=primary` keeps the physical storage key, maps ID lookup to
that key and scans for the other predicates. It omits secondary indexes on
SQLite and SQL Server too. It is separate from `--primary-index`, which selects
how SegmentCore implements its primary lookup. The runner checks the effective
InterfaceDB range plan, SQLite query plans and both relational index catalogs.
The catalog verifies index presence, without making claims about which plan
SQL Server chose. Keep primary-only figures separate from indexed figures.

Every local case still uses durable commits, full objects, normal write protection
and snapshot checks. Local calls do not go through a TCP server. To measure the
authenticated client path, use `--typed-tcp-comparison`. Its independent
`--features` selection accepts `notifications`, `metrics`, `traces` and
`encryption`. TLS, authentication and authorization remain mandatory even with
`none`. The default `--auth=password` uses a real single-account login on a shared
alias with connection login enabled at both ends. The separate `--auth=jwt`
workload verifies that a second valid subject sees an empty snapshot.
`Scripts/Measure-RepositoryFeatures.ps1` uses the same defaults. Pass
`-TcpAuthentication jwt` to reproduce the subject-isolated profile.
An enabled subscription must deliver its registration hint and at least
one subsequent invalidation after writes. These hints may coalesce. They are
counted separately from local per-object events.

### Example runs

Use a fresh output directory and a task-specific scratch directory. The following
PowerShell commands use an already built Release runner. On Windows set
`TEMP` and `TMP` for the process under `C:\Temp` before running individual
commands. Restore them when the shell is done.

```powershell
$runner = 'StorageBenchmarks.Transactions/bin/Release/net10.0/StorageBenchmarks.Transactions.dll'
dotnet $runner --comparison-self-test
$local = @('--sql-comparison','--cache=MetadataOnly','--skip-file','--include-atlas',
    '--compare-serializers','--records=10000','--key-prefixes=8')
dotnet $runner @local --features=none --indexes=primary --insert-batch=200 --output=artifacts/primary.json
dotnet $runner @local --features=none --indexes=standard --insert-batch=200 --output=artifacts/indexed.json
dotnet $runner @local --features=notifications,metrics --insert-batch=200 --output=artifacts/listeners.json
dotnet $runner @local --features=all --seed-batch=200 --output=artifacts/complete.json
dotnet $runner --typed-tcp-comparison --features=all --records=512 --output=artifacts/typed.json
```

The self-test uses embedded stores and a loopback TCP host and requires no
external SQL Server. For the dedicated SQL Server controls add
`--include-sqlserver --include-sqlserver-dapper`. Add `--sql-bulk-copy` on a
grouped insert run. The commands above keep the runner's default explicit flush.
Use the same durability strategy for both sides of a feature comparison.

### Repeating a series

[Measure-RepositoryFeatures.ps1](../../Scripts/Measure-RepositoryFeatures.ps1)
starts one process at a time from a fixed Release directory. PowerShell 7.2 or
later is required. The script creates a fresh process-specific scratch folder
under `C:\Temp` on Windows and sets no user or system variables. Select
`-IncludeSqlServer` only for a dedicated configured benchmark database. Leave
it off to run the other adapters. Use `-PlanOnly` to inspect the arguments
without starting any measurements.

```powershell
$bin = 'StorageBenchmarks.Transactions/bin/Release/net10.0'
./Scripts/Measure-RepositoryFeatures.ps1 -BinaryDirectory $bin -OutputDirectory artifacts/feature-cost -Series feature
python Scripts/summarize_repository_features.py artifacts/feature-cost
./Scripts/Measure-RepositoryFeatures.ps1 -BinaryDirectory $bin -OutputDirectory artifacts/sql-profiles -IncludeSqlServer
python Scripts/summarize_repository_features.py artifacts/sql-profiles
./Scripts/Measure-RepositoryFeatures.ps1 -BinaryDirectory $bin -OutputDirectory artifacts/range-cost -Series range
python Scripts/summarize_repository_features.py artifacts/range-cost
```

The default matrix has 29 cases and three rounds. The second round reverses
case order and local engine order. The third rotates the case order.
The optional `range` series runs six combinations on the same 948-object
range, with 10,000 stored records. Select `-Series delivery256,delivery4096`
to compare those two group sizes for 32,768 measured objects each, with and
without subscribers. Other series include `mixed`, `feature`,
`file`, `tcp-mp`, `tcp-pb`, `single`, `batch`, `wide1024`, `wide4096`,
`flushsingle` and `flushbatch`. Choose `-Rounds 1` for a smoke check.
`-Resume` skips successful reports only when the saved plan and assembly
hashes match. Preserve failed results for investigation.

The [summarizer](../../Scripts/summarize_repository_features.py) uses Python
3.10+ and the standard library. It checks the complete set of reports,
validates the controls and recomputes percentiles from the raw samples.
It writes one row per operation and run in `trials.csv`, then writes
`medians.csv` including the minimum and maximum p50 and throughput across
runs. `WriterRowsPerSec` covers acknowledgements. `ThroughDeliveryRowsPerSec`
is available for local subscriptions. The aggregate is the median of the
per-run throughputs. A short or noisy series cannot establish a production
latency guarantee.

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
default in this runner, and optional background maintenance. The repositories
retain revision checks. Optional listeners, watchers, telemetry and encryption
start disabled in the comparison. SQLite uses WAL and synchronous FULL.
The adapters retain open connections between calls. SQL Server obtains a
pooled connection per call. No operating-system cache eviction is performed.

In the standard profile SQL has an Id primary key and separate indexes on Age,
Role, Name, Content and the application Revision. SQLite's fixed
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

Use `--insert-only` for individual saves, `--insert-batch=200` for one bulk
call per group or `--concurrent-writers=4` to issue independent saves together.
A group must divide the record count. Maximums are 4,096 rows in a bulk call
or 32 simultaneous saves. Three warm-up groups remain under distinct keys.
The runner checks every row before and after reopen and includes the warm-up
keys in a separate range check. Timing covers only the measured rows.

A group uses `SaveManyAsync`, a SQLite transaction or a parameterized SQL Server
multi-row insert. File retains its per-object publication protocol. Bulk calls
make no promise of a single physical write or matching atomicity across engines.
The concurrent variant waits for all independent saves before launching the
next group. A timing sample covers the **whole group**.

Add `--include-sqlserver --sql-bulk-copy` for a separate `SqlBulkCopy` adapter.
The timer includes the pooled connection, building the six-column `DataTable`,
mapping, sending and committing each group. Each group has its own transaction.
The adapter requests constraint and trigger checks and preserves nulls.
Parameterized SQL Server and Dapper support up to 256 rows in this runner.
Above that limit use bulk copy alone without the Dapper switch. SQLite and both
InterfaceDB serializers can still run alongside it.

`WriteWindows` reports measured rows and elapsed `WriterMs` across all groups.
For local repository notifications, `ThroughSubscriberDeliveryMs` also includes
the final mailbox drain. Earlier callbacks can run during subsequent writes.
There is no artificial wait per object. Use 1,000 × rows divided by the relevant
elapsed milliseconds for throughput. The per-operation p50 and p95 measure
acknowledgement. The aggregate `SubscriberDrainMs` includes waits outside the
timed phases and must not be added to a through-delivery time. Event counts
also include untimed warm-ups and validation writes.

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
admission over TLS, full typed queries,
a revision-checked save and incremental reads. It verifies full initial and
final snapshots. Add `--protobuf` to run that same typed workload using the
Protobuf envelope. The default is MessagePack. This changes the registered
serializer and its compatibility identifier. TCP keeps its normal command
framing. An established encoded session does different work.

For a correctness pass on a matching source build, use a fresh output path and run

```powershell
dotnet $runner --typed-tcp-comparison --verify-only --id-batches --records=10000 --auth=password --server-search --update-width=8 --output=artifacts/check-password.json
dotnet $runner --typed-tcp-comparison --verify-only --id-batches --records=10000 --auth=jwt --server-search --output=artifacts/check-jwt.json
```

- `--verify-only` runs the selected operations with three single-record updates and a new
  client for the final snapshot. It reports zero iterations and an empty metrics list.
  Use a separate test to stop and reopen the store. The 10,000-record fixture must return
  948 distinct full records for the initial age range. See `VerifiedRangeCount`.
- `--id-batches` adds exact physical ID lists of 8, 32 and 128 items. Each list checks order,
  fields, keys and revisions. A separate check covers a missing ID and a duplicate. JWT
  checks include another subject. In timed runs a sample covers one complete list.
- `--update-width=1` through `16` configures the shared, plain MessagePack password case.
  Width 1 keeps serial writes. Wider values opt into concurrent updates. A single client
  exercises negotiation and request ordering. Use independent clients for writer scaling.
- Keep verification and update width separate from `--paired-record-access`. Run
  `--measure-index-build` separately from verification. See [TCP diagnostics](../../documentation/record-batches-and-tcp-tracing.md)
  for the scope of each counter.

The password run reports client initialization and password requests separately from
warm `get-by-record-id` calls. A fresh client opens separate discovery and data
connections. Use `--page-size=1` through `--page-size=1024` to set the benchmark
page limit at both ends (default 256). Match authentication, page size, feature flags
and data policy before claiming an improvement. The runner uses real TCP on loopback
in one process. Use separate client and server processes for cross-engine results.

Add `--server-search` to the typed runner to use the deployed indexes for exact and
range queries and to include ordinal prefix, suffix and substring checks. It verifies
each matching object against the input, checks that the host created indexes and reports
`HostIndexesCreated`. The normal warmups include the first index build. These are
warm measurements. Keep the switch off for the original workload. Use a new output
file for each run. The switch also works with `--protobuf` and with `--record-access`.
Host search cannot read client-encrypted envelopes. For encryption, use the approved
record view and keep the storage keys on the trusted host. Use separate runs for the
two configurations instead of `--paired-record-access` with this switch.

For stable, plain projections add `--reuse-projected-index` to `--server-search --record-access`.
Compare with the same options without reuse. `HostProjectedIndexRowsIncludingWarmup` counts
views decoded **for index construction** on the server, excluding client objects and returning
matches. `HostIndexesBySearchIncludingWarmup` counts the property indexes created during the
search series. `FirstSearchCallMs` includes first-use work for each query shape. After timed
writes, a separate exact lookup checks the latest object, key and revision. See
`HostProjectedIndexRowsAfterUpdates` for the amount of refresh work. Expired history or a
large change window can require a complete rebuild.

Use `--measure-index-build` with `--auth=password --server-search --record-access` to
measure up to nine extra exact searches after the timed workload. Two authenticated
clients alternate batch limits to force a fresh directory and check every build decoded
the full collection. `IndexRebuildMs` includes the public call and object validation.
A repeated login inside those measurements fails the trial. See the
[projected index comparison](../../documentation/tcp-projected-index-reuse.md).

```powershell
dotnet $runner --typed-tcp-comparison --server-search --records=128 --iterations=3 --output=artifacts/typed-search.json
```

Add `--record-access` to the typed runner for the approved six-field view with a
host write policy. Use `--features=none` for TLS, the selected authentication profile and durable
commits alone, or `--features=all` to also enable encryption, change notifications,
metrics and traces on this path. The runner checks exact physical keys, revisions,
all application fields and, with JWT, a second subject. `get-by-storage-key` uses the same
repository across calls. In JWT mode `fresh-record-id` and `fresh-storage-key` each create and
dispose a new repository per sample. A fresh client does not imply a cold server.
See the [December TCP comparison](../../documentation/tcp-record-performance-20261220.md).

For a same-process comparison, replace `--record-access` with
`--paired-record-access`. This starts two separate loopback hosts and databases
and uses 32 warm-up pairs per operation. Measured calls run sequentially. The
opaque call runs first on even zero-based pairs and the protected call runs first
on odd pairs. Use an even number such as `--iterations=128` to balance the order.
The JSON contains both reports and the original sample order. To compare
adjacent pairs, average the two protected times and subtract the average of the
two opaque times. Report the median of these differences across all complete
four-call groups. Keep these results separate from the single-host timings.

On Windows set `TEMP` and `TMP` for the benchmark process to a task-specific
folder under `C:\Temp`. Reports need a separate path so they survive scratch
cleanup. Use the dedicated benchmark database for SQL Server.

## Measuring typed batch inserts

Use the optional `--batch-profile` on a disposable, plain, password-authenticated
typed TCP run. The ordinary benchmark still seeds 500 records per call with insert
tracing disabled. A profile uses 200 per call, including a shorter last call, with
discovery login, mutation reads and commit cursors enabled. The host still uses the
normal durable engine, TLS and account checks. The data store is independent of
the SegmentCore credentials store.

```powershell
dotnet $runner --typed-tcp-comparison --auth=password --records=601 --verify-only --batch-profile=grouped --tcp-store=atlas-wal --protobuf --output=artifacts/atlas-check.json
dotnet $runner --typed-tcp-comparison --auth=password --records=600 --batch-profile=separate --tcp-store=segmentcore-wal --output=artifacts/separate.json
dotnet $runner --typed-tcp-comparison --auth=password --records=600 --batch-profile=grouped --tcp-store=segmentcore-wal --output=artifacts/grouped.json
```

| Setting | Meaning |
| --- | --- |
| `--tcp-store=segmentcore` or `atlas` | Participant commit. SegmentCore is the default. |
| `--tcp-store=segmentcore-wal` or `atlas-wal` | Mutation write-ahead log. These are different store configurations. |
| `--batch-profile=separate` | Request individual control writes. Both codecs declare stable values for this six-field fixture. |
| `--batch-profile=grouped` | Request a grouped write on the same stable mapping. |
| `--batch-profile=serializer-default` | Request grouping while keeping the serializer's normal eligibility. Protobuf opts out by default. |

Only the deterministic benchmark mapping opts into retained Protobuf index values.
Authentication by JWT, record projection, encryption, concurrent-update width and
host search use separate tests. The runner rejects incompatible combinations.

Inspect `InsertBatches.Calls`. Each row reports the number of objects submitted,
the dependent replies, actual three-request control writes, commit replies and
elapsed `SaveManyAsync` milliseconds including acknowledgement. A value of zero
for `GroupedControlWrites` means the request followed the separate path, even if
the option was enabled. Verification-only mode leaves elapsed time null. A
single remaining row is ineligible. Keep initialization, the first insert and
any short final group separate from warm, full groups. Validate every object
and the indexed range with the runner's subsequent reads. This same-process
diagnostic includes listener cost. Use independent processes for headline rates.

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
