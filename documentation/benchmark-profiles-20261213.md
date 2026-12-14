# What optional features cost in the repository benchmarks

13 December 2026 · Windows Release · production source at `18f711a`

**Keep the application defaults.** With 200 objects per call, SegmentCore
saved about 29,400–31,400 objects/s and SQL Server bulk copy saved 19,444.
At 4,096 objects per call SQL Server bulk copy led both InterfaceDB engines.
The local notification workload reduced throughput by 10–24% depending on
engine and serializer. The results support profiling bulk writes and encrypted
reads while keeping the guarantees applications use.

## What the switches control

The [runner guide](../StorageBenchmarks.Transactions/ProductionGate/SQL_COMPARISON.md)
and [repeatable matrix](../Scripts/Measure-RepositoryFeatures.ps1) describe the
benchmark-only switches. `--features=none` adds no optional subscribers, File
watcher, scheduled maintenance, telemetry listeners or envelope encryption.
`--features=notifications` attaches real repository subscribers. A comma-separated
list selects a combination. `--features=all` activates every applicable option.
The output records what each adapter actually used.

These disposable databases keep durable saves, revision protection, full-object
reads and reopen checks. Applications retain their configured security, cache,
storage and event behavior. SQL controls do no extra subscriber or encryption
work. Authenticated TCP has its own results below.

## Complete object reads

Median p50 in milliseconds for 10,000 stored objects, 25 timed calls per
shape in each of three processes. MP means MessagePack and PB means Protobuf.
Both SQL direct readers and Dapper construct objects. Every adapter consumes
all six fields and checks result counts and checksums inside the timer.

| Query · objects | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact · 1 | 0.0180 | 0.0089 | 0.0078 | 0.0085 | 0.0948 | 0.1083 | 0.0201 | 0.0230 |
| Range · 948 | 1.2965 | 1.1384 | 1.2075 | 1.1804 | 1.7279 | 1.4505 | 1.1561 | 1.4247 |
| Combined · 3,251 | 4.7496 | 3.9481 | 3.5986 | 3.5368 | 4.6102 | 4.3605 | 4.0167 | 5.1662 |
| Prefix · 1,000 | 1.9629 | 1.6310 | 1.7874 | 1.9243 | 3.5508 | 3.4784 | 1.1139 | 1.4041 |
| Suffix · 20 | 0.2645 | 0.1946 | 0.2020 | 0.2302 | 16.1848 | 16.3925 | 1.0156 | 1.0374 |
| Contains · 39 | 0.1643 | 0.1549 | 0.1438 | 0.1585 | 24.4219 | 24.5508 | 0.9157 | 0.9269 |

The standard profile uses each system's normal benchmark indexes. InterfaceDB
has additional suffix and substring indexes. SQL used ordinary B-trees. Keep
that asymmetry in mind for text queries. The `--indexes=primary` control
removed secondary indexes on every engine. The MessagePack range rose from
1.30 to 9.15 ms on SegmentCore and from 1.21 to 8.17 ms on Atlas.

A separate 65-call range experiment on each of three runs isolated envelope
encryption. Across four combinations of engine and format, p50 ranged from
1.11–1.20 ms with optional work off and 7.39–8.06 ms with encryption alone.
That includes the complete encrypted read path. The measurement cannot
attribute the difference to the cipher alone.

## Durable inserts

Median acknowledged objects/s. Each row compares the same measured volume
and group size across engines. Dashes indicate unmeasured combinations.

| Objects per call · total | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SqlBulkCopy | SQLite |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 · 10,000 | 4,572 | 5,422 | 5,105 | 5,057 | 4,221 | 4,404 | — | 304 |
| 200 · 10,000 | 29,437 | 31,352 | 19,285 | 19,759 | 8,505 | 4,202 | 19,444 | 29,415 |
| 1,024 · 32,768 | 26,576 | 38,521 | 31,327 | 30,649 | — | — | 39,991 | 70,530 |
| 4,096 · 32,768 | 31,248 | 35,497 | 31,277 | 32,068 | — | — | 52,491 | 99,881 |

SegmentCore and Atlas used **WriteThrough** for these rows. The separate
1,000-single-save control with the runner's default **ExplicitFlush** delivered
284–318 objects/s on these engines and 3,608–3,658 on SQL Server. Results
depend heavily on the flush strategy and hardware. No defaults changed.

`SaveManyAsync`, parameterized statements, SQLite transactions and
`SqlBulkCopy` have different internal work and atomicity. The bulk-copy
timer includes building the six-column table, acquiring a pooled connection,
transferring the group and committing. A group size does not specify a physical
write count. At 200 objects per call, SegmentCore MessagePack beat bulk copy on throughput,
but its group p95 was 19.34 ms against bulk copy's 11.69 ms.

### Same measured volume at two group sizes

A separate series inserted 32,768 objects per case. The SQL controls repeat
unchanged in every profile. The table shows the optional-work-off runs.

| Objects per call | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SqlBulkCopy | SQLite |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 256 | 25,754 | 34,748 | 30,402 | 27,819 | 23,948 | 31,799 |
| 4,096 | 26,965 | 35,741 | 29,186 | 32,148 | 52,862 | 101,271 |

Three untimed warm-up groups remain in each store. Larger groups therefore
start with more records. The widest series has eight measured groups per
process, so tail estimates there are especially sensitive to outliers.

## Cost of optional work

This independent series holds everything else fixed, with 10,000 inserts
in groups of 200. The unit is objects/s through the last subscriber when
enabled, otherwise through the last acknowledgement. Callbacks can overlap
later writes. Each consumes all fields. Compare to this table's own control.

| Enabled workload | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB |
| --- | ---: | ---: | ---: | ---: |
| None | 29,753 | 29,766 | 20,240 | 20,602 |
| Storage events | 25,249 | 24,533 | 15,496 | 18,981 |
| Repository notifications | 22,722 | 25,443 | 17,239 | 18,493 |
| Metrics | 29,130 | 26,627 | 19,879 | 18,958 |
| Traces | 28,015 | 25,280 | 17,733 | 18,659 |
| Scheduled maintenance | 28,630 | 28,429 | 18,781 | 19,874 |
| Encryption | 22,735 | 20,910 | 17,650 | 19,176 |
| All applicable | 17,959 | 18,193 | 13,322 | 15,488 |

Telemetry used in-process listeners. There were 120 observed checkpoints
including shutdown and no observed compactions. Longer sustained writes
would be needed to price compaction. Small differences can reflect run noise.

File stored 512 objects in groups of 64. MessagePack throughput was 302/s
with optional work off, 292/s with notifications and 287/s with all features.

Loopback TCP retained TLS, signed JWT validation, required scopes and
per-subject isolation. The second valid subject saw zero records in all
18 sessions. MessagePack existing-object save p50 was 20.02 ms with optional
work off, 20.21 ms with notifications and 24.22 ms with all applicable work.
TCP change hints can coalesce. The test checked registration separately from
later changes. These timings exclude WAN conditions and live identity providers.

## Method and checks

- Ryzen 9 3950X, Windows 10 build 19045, .NET 10.0.14, SQL Server Developer
  16.0.1000.6 with delayed durability disabled and SQLite 3.53.4 WAL FULL.
  Metadata-only object caching, eight key prefixes for the main log-engine
  series and warm operating-system caches.
- 123 fresh Release processes, three runs per case in varied order, 600,156
  timed samples. Rates use measured rows divided by elapsed wall time within
  each run, then the median across runs. Latencies use the median of run
  percentiles. Reopening checked all stored fields.
- 2,755,572 logical subscriber callbacks including warm-ups passed count and
  checksum checks. No observed watcher errors, telemetry drops or export failures.
- Of 384 compared DLLs, only the benchmark executable assembly changed. The
  original and updated runners agreed on query shapes and result counts for
  all 112 control measurements. The Windows suites had 1,838 passes, 13 skips and zero
  failures. A separate 50 integration checks passed.
- These experiments cover one machine. They do not establish power-loss behavior,
  loaded-server capacity or production latency guarantees.
