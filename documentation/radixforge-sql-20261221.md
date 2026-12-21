# RadixForge 1.2.0 in InterfaceDB versus SQLite and SQL Server

21 December 2026 · Windows x64 · .NET 10 Release · source at *2dce2a8* with only the two RadixForge version references changed for the new build.

**Keep the dependency upgrade, with a performance caveat for small batches.** Replacing 2,048 records with two substring indexes took 78.5–81.8% less time across tests with and without a subscriber. New inserts at 4,096 per call gained 15–33% throughput. These numbers apply to different operations. Single-record updates and most ordinary reads changed much less. At 64 updates per call the 95th percentile worsened. At 200 inserts per call, repeated measurements showed a roughly 5–6% throughput loss on SegmentCore MP and Atlas PB. Profile those paths next.

[Comparison data](measurements/radixforge-sql-20261221.csv) · [Main and update runs](measurements/radixforge-runs-20261221.csv)

## Reading these results

The main comparison shows medians across four fresh processes per InterfaceDB build. SQL columns pool the eight control runs for each workload. The revision-checked update workload has four SQL runs per variant. MP means MessagePack, PB means Protobuf. Lower milliseconds and higher objects per second are better. A positive improvement means less time, higher throughput or fewer bytes allocated. A dash marks an unmeasured combination.

The [comparison runner](../StorageBenchmarks.Transactions/ProductionGate/RepositorySqlComparison.cs) times full objects on direct SQL and Dapper paths. Every timed query checks the returned count and a checksum across ID, name, age, role, content and revision. Full snapshots and reopen checks also compare individual field values. All benchmarks use one local client. They exclude the InterfaceDB TCP connector, application authentication and replication. SQL Server ran on the same machine.

## Replacing existing records

The separate update fixture uses 32,768 records with two substring-indexed strings. Each process updates 64 records per call, then one at a time, then replaces the same 2,048 records per call. It verifies the original and updated data and checks every key and revision after reopening. This is a deliberate stress test of index maintenance.

**Median milliseconds per call, no subscriber.**

| Workload | SegmentCore MP | Atlas MP | SQLite | SQL Server |
| --- | ---: | ---: | ---: | ---: |
| Update 1 | 3.105 | 3.058 | 3.088 | 0.1786 |
| Update 64 | 3.656 | 3.610 | 10.80 | 2.405 |
| Update 2,048 | 36.12 | 42.85 | 12.89 | 58.17 |
| Read 1,000 by substring | 0.6826 | 0.7725 | 6.005 | 8.594 |

The same keys and strings were used for all four engines. Each batch uses a transaction and checks the expected revision. Each SQL control also had to reject a stale two-row transaction without changing either row. SQLite used a prepared update in a transaction. SQL Server used one parameterized update for a single row and one transaction with OPENJSON for a batch, including client serialization in the timer. Both SQL stores used ordinary indexes on the two text columns. InterfaceDB maintained substring indexes and returned the saved objects and envelopes. SQL returned the affected count. The SQL timings describe those particular implementations.

**SQL Server update cross-check.** Two SQL paths were run back to back in alternating order on the same fixture. A single update in this control uses the same parameterized SQL in both arms. Batches either use OPENJSON again or bulk copy the input into a connection-private staging table and apply a single joined update within the same transaction. Batch preparation, transfer, revision check, table reset and commit are timed.

| Update group | SegmentCore MP | Atlas MP | SQLite | SQL Server JSON | SQL Server JSON repeat | SQL bulk staging |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 3.656 | 3.610 | 10.80 | 2.405 | 2.462 | 5.123 |
| 2,048 | 36.12 | 42.85 | 12.89 | 58.17 | 58.69 | 49.74 |

At 2,048 updates, bulk staging cut the SQL Server median to 49.74 ms, compared with 58.17 ms in the original JSON run and 58.69 ms on repeat. Both InterfaceDB engines were faster at the median. Bulk staging had a lower median of the slowest calls at 53.57 ms, compared with 59.54 ms on SegmentCore and 57.60 ms on Atlas. SQLite led at 12.89 ms. For 64 updates, SQL Server JSON was the fastest choice tested. Different schema, storage or client choices could change these rankings.

**Before and after, milliseconds per call.**

| Workload | Engine | 1.1.0 → 1.2.0 | Improvement | Faster pairs | p95 ms · old → new | Allocated bytes saved |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Update 1 | SegmentCore MP | 3.053 → 3.105 | -1.7% | 1/4 | 3.229 → 3.195 | +22.3% |
| Update 1 | Atlas MP | 3.067 → 3.058 | +0.3% | 2/4 | 3.181 → 3.152 | +7.5% |
| Update 64 | SegmentCore MP | 3.646 → 3.656 | -0.3% | 2/4 | 5.900 → 10.18 | +67.7% |
| Update 64 | Atlas MP | 3.605 → 3.610 | -0.1% | 1/4 | 7.231 → 8.578 | +65.4% |
| Update 2,048 | SegmentCore MP | 198.8 → 36.12 | +81.8% | 4/4 | 212.6 → 59.54 | +77.5% |
| Update 2,048 | Atlas MP | 200.5 → 42.85 | +78.6% | 4/4 | 214.0 → 57.60 | +74.7% |
| Update 2,048 · subscriber | SegmentCore MP | 209.6 → 42.04 | +79.9% | 4/4 | 230.1 → 60.23 | +73.5% |
| Update 2,048 · subscriber | Atlas MP | 211.9 → 45.54 | +78.5% | 4/4 | 223.9 → 66.99 | +71.0% |

The large replacement result repeated in all four pairs for both engines, with and without a subscriber. Managed bytes allocated per 2,048-record save fell by 75–78% without subscribers and by 71–74% with one. With 64 updates per call the median stayed close to 3.6 ms, the 95th percentile rose and the 99th percentile improved substantially. Completing the full 512-call sequence took 46–47% less time. A service with a p95 target needs to check that target separately.

Across both engines and subscription settings, **every 1.1.0 call longer than 100 ms occurred at a 32-call boundary**. There were 256 such calls in 8,192 measured calls on 1.1.0, and zero on 1.2.0. A replacement contributes two pending mutations per substring index. At 64 records per call, 32 calls reach the existing 4,096 threshold. Median time for those boundary calls fell from roughly 188–191 ms to 31–40 ms. This pattern is consistent with faster index compaction. It does not isolate time spent in any single method. [Periodic timing data](measurements/radixforge-update-periods-20261221.csv).

**Total time for 512 calls updating 64 records.** Compare the median total time across runs with the per-call p95 above. The 2,048-record workload has only 16 timed calls per run, so its p95 is the slowest call in each process.

| Engine | Subscriber | 512 calls · ms, old → new | Time saved | p95 ms · old → new | p99 ms · old → new |
| --- | ---: | ---: | ---: | ---: | ---: |
| SegmentCore MP | Off | 4,924.3 → 2,632.7 | +46.5% | 5.900 → 10.18 | 191.5 → 45.72 |
| Atlas MP | Off | 4,989.7 → 2,622.5 | +47.4% | 7.231 → 8.578 | 194.5 → 43.03 |
| SegmentCore MP | On | 5,204.6 → 2,751.1 | +47.1% | 12.90 → 14.58 | 192.3 → 32.99 |
| Atlas MP | On | 5,330.7 → 2,862.3 | +46.3% | 13.19 → 16.63 | 193.5 → 33.74 |

For each build and engine the subscription test delivered all 102,592 expected changes per run, checked by record. Execution times stop when the save returns. The notification drain and reads verifying current and stale values take place outside the timer. Throughput for this fixture uses summed save times. The six-field runner below measures the complete writer window.

## Reading full objects

**10,000 records · median milliseconds per call.** Each regular query has 45 timed iterations after warm-up. The known-key probe has 1,000 iterations. The full snapshot has ten.

| Operation · objects | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQLite | SQLite Dapper | SQL Server | SQL Server Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact · 1 | 0.0088 | 0.0087 | 0.0082 | 0.0084 | 0.0204 | 0.0230 | 0.1051 | 0.0956 |
| Range · 948 | 1.069 | 1.039 | 1.083 | 1.038 | 1.151 | 1.437 | 1.715 | 1.397 |
| Combined · 3,251 | 4.053 | 3.885 | 3.223 | 3.196 | 4.009 | 4.981 | 4.595 | 4.024 |
| Prefix · 1,000 | 1.545 | 1.425 | 1.412 | 1.341 | 1.122 | 1.415 | 3.591 | 3.379 |
| Suffix · 20 | 0.2099 | 0.1920 | 0.1997 | 0.2059 | 1.025 | 1.037 | 15.59 | 15.57 |
| Contains · 39 | 0.1339 | 0.1540 | 0.1423 | 0.1517 | 0.9158 | 0.9261 | 23.95 | 23.87 |
| Ordinal prefix · 1,000 | 0.9489 | 1.002 | 1.087 | 1.101 | — | — | — | — |
| Ordinal suffix · 20 | 0.1043 | 0.1035 | 0.1050 | 0.1077 | — | — | — | — |
| Known key · 1 | 0.0036 | 0.0039 | 0.0036 | 0.0037 | 0.0204 | 0.0230 | 0.1051 | 0.0964 |
| Complete snapshot · 10,000 | 18.79 | 15.85 | 19.30 | 17.50 | 10.05 | 13.06 | 16.12 | 10.54 |

At 10,000 records all four InterfaceDB combinations beat both SQL readers on exact, range and substring queries. Atlas led the 3,251-record combined filter. SQLite led the standard prefix search. When the fixture grew to 50,000, SQL Server Dapper led the 4,758-object range and 16,266-object combined filter. InterfaceDB still led exact and substring searches. Most of the text-search advantage was already present in 1.1.0.

InterfaceDB has extra substring and suffix indexes. SQLite used its B-tree indexes for exact, range, prefix and combined queries. Its plans showed scans for suffix and substring. SQL Server used LIKE and CHARINDEX for text matching. The .NET default prefix and suffix preserve culture-sensitive behavior. The explicitly ordinal variants have their own InterfaceDB measurements. The ASCII fixture produced the same matching records. These tests do not establish how a separate SQL text index would perform.

**50,000 records · median milliseconds per call.** There were 25 timed iterations per regular query. Reopen, full-snapshot and index checks applied at this size too.

| Operation · objects | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQLite | SQLite Dapper | SQL Server | SQL Server Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact · 1 | 0.0087 | 0.0097 | 0.0083 | 0.0086 | 0.0209 | 0.0238 | 0.0994 | 0.0989 |
| Range · 4,758 | 8.719 | 8.084 | 8.405 | 7.387 | 18.79 | 20.56 | 8.298 | 6.502 |
| Combined · 16,266 | 37.51 | 36.57 | 34.52 | 33.05 | 74.12 | 82.40 | 30.35 | 28.07 |
| Prefix · 1,000 | 2.501 | 2.436 | 2.381 | 2.592 | 1.117 | 1.442 | 13.10 | 12.79 |
| Suffix · 96 | 1.348 | 1.391 | 1.285 | 1.224 | 8.017 | 8.103 | 77.60 | 77.33 |
| Contains · 195 | 0.6143 | 0.5578 | 0.4773 | 0.4405 | 7.416 | 7.517 | 118.3 | 118.1 |
| Ordinal prefix · 1,000 | 2.242 | 1.130 | 1.212 | 1.192 | — | — | — | — |
| Ordinal suffix · 96 | 0.4476 | 0.3925 | 0.3543 | 0.3116 | — | — | — | — |
| Known key · 1 | 0.0037 | 0.0040 | 0.0034 | 0.0037 | 0.0208 | 0.0235 | 0.0998 | 0.0974 |
| Complete snapshot · 50,000 | 102.0 | 97.55 | 110.7 | 98.85 | 74.70 | 95.99 | 91.50 | 82.49 |

**Which reads changed with the dependency?** Each cell shows 1.1.0 → 1.2.0 in milliseconds, at 10,000 records.

| Engine | Exact | Range | Combined | Prefix | Suffix | Contains |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| SegmentCore MP | 0.0107 → 0.0088 | 1.137 → 1.069 | 4.118 → 4.053 | 1.641 → 1.545 | 0.2223 → 0.2099 | 0.1432 → 0.1339 |
| SegmentCore PB | 0.0088 → 0.0087 | 1.058 → 1.039 | 3.759 → 3.885 | 1.697 → 1.425 | 0.2089 → 0.1920 | 0.1471 → 0.1540 |
| Atlas MP | 0.0084 → 0.0082 | 1.107 → 1.083 | 3.279 → 3.223 | 1.372 → 1.412 | 0.1895 → 0.1997 | 0.1432 → 0.1423 |
| Atlas PB | 0.0083 → 0.0084 | 1.058 → 1.038 | 3.148 → 3.196 | 1.365 → 1.341 | 0.1981 → 0.2059 | 0.1552 → 0.1517 |

## Durable inserts

Median **acknowledged objects per second** over the entire writer window. Each group is one API call. For example, 200 per call gives 50 measured groups over 10,000 inserts. A group can require multiple physical writes. The runner uses three extra warm-up calls per engine, excludes them from throughput, and verifies their data alongside the measured records.

WriteThrough is an opt-in InterfaceDB durability strategy. ExplicitFlush is the runner default. Neither setting was changed for applications. These results depend on storage hardware. SQL Server had delayed durability disabled. SQLite used WAL and synchronous FULL.

| Mode · group / total | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQLite | SQLite Dapper | SQL Server | SQL Server Dapper | SQL bulk copy |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| WriteThrough · 1 / 10k | 5,324 | 5,972 | 5,343 | 4,825 | 307 | 310 | 4,399 | 4,363 | — |
| WriteThrough · 200 / 10k | 32,422 | 33,090 | 21,325 | 19,941 | 31,127 | 29,081 | 9,041 | 4,082 | 21,604 |
| WriteThrough · 1,024 / 32,768 | 34,897 | 42,758 | 32,945 | 29,627 | 69,380 | 60,745 | — | — | 41,211 |
| WriteThrough · 4,096 / 32,768 | 42,387 | 42,648 | 36,570 | 34,622 | 104,436 | 82,434 | — | — | 51,109 |
| ExplicitFlush · 1 / 1k | 316 | 321 | 298 | 301 | 311 | 308 | 3,755 | 3,656 | — |
| ExplicitFlush · 200 / 10k | 22,120 | 23,463 | 16,079 | 15,549 | 31,809 | 28,120 | 9,058 | 3,999 | 20,936 |

With WriteThrough, SegmentCore led the main 200-record test, ahead of SQLite direct and SQL Server bulk copy. The margin over SQLite was small and did not hold up as a reliable lead in the extra InterfaceDB runs below. At 1,024, SQLite led and SegmentCore PB narrowly exceeded SQL bulk copy. At 4,096, both SQL bulk copy and SQLite led all InterfaceDB builds. The package still cut allocation per 4,096-record group by 27–28%. For a single insert, switching between the two existing flush profiles changed the rankings more than changing this package. SQL Server led single inserts against ExplicitFlush, which was close to SQLite. WriteThrough put all four InterfaceDB combinations above SQL Server on this machine. Keep the durability choice tied to deployment requirements and validated storage behavior.

SQL bulk copy includes preparing the six-column data table, acquiring a connection, transferring the rows and committing. Above 256 objects per call the runner uses only bulk copy for SQL Server because its parameterized inserts have a limit. Physical write counts depend on the engine.

**Before and after, objects per second.** The p95 column is per-call latency. With 4,096 records per group there are eight timed calls per run, so p95 is the slowest call.

| Workload | Engine | 1.1.0 → 1.2.0 | Improvement | Faster pairs | p95 ms · old → new | Allocated bytes saved |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| WriteThrough · 1 / 10k | SegmentCore MP | 5,489 → 5,324 | -3.0% | 2/4 | 0.2069 → 0.2261 | +3.5% |
| WriteThrough · 1 / 10k | SegmentCore PB | 5,852 → 5,972 | +2.1% | 2/4 | 0.1963 → 0.1998 | +3.8% |
| WriteThrough · 1 / 10k | Atlas MP | 5,415 → 5,343 | -1.3% | 2/4 | 0.1903 → 0.2067 | +3.5% |
| WriteThrough · 1 / 10k | Atlas PB | 4,804 → 4,825 | +0.4% | 1/4 | 0.2178 → 0.2215 | +3.3% |
| WriteThrough · 200 / 10k | SegmentCore MP | 31,994 → 32,422 | +1.3% | 1/4 | 19.57 → 19.38 | +4.5% |
| WriteThrough · 200 / 10k | SegmentCore PB | 33,251 → 33,090 | -0.5% | 2/4 | 19.06 → 20.78 | +4.5% |
| WriteThrough · 200 / 10k | Atlas MP | 22,025 → 21,325 | -3.2% | 0/4 | 18.15 → 19.57 | +3.8% |
| WriteThrough · 200 / 10k | Atlas PB | 20,853 → 19,941 | -4.4% | 0/4 | 24.51 → 23.05 | +4.2% |
| WriteThrough · 1,024 / 32,768 | SegmentCore MP | 33,425 → 34,897 | +4.4% | 3/4 | 65.13 → 53.83 | +17.4% |
| WriteThrough · 1,024 / 32,768 | SegmentCore PB | 40,642 → 42,758 | +5.2% | 3/4 | 56.60 → 44.46 | +18.2% |
| WriteThrough · 1,024 / 32,768 | Atlas MP | 31,011 → 32,945 | +6.2% | 4/4 | 83.71 → 81.53 | +15.9% |
| WriteThrough · 1,024 / 32,768 | Atlas PB | 27,688 → 29,627 | +7.0% | 4/4 | 89.98 → 79.15 | +16.0% |
| WriteThrough · 4,096 / 32,768 | SegmentCore MP | 31,794 → 42,387 | +33.3% | 4/4 | 184.5 → 137.5 | +28.4% |
| WriteThrough · 4,096 / 32,768 | SegmentCore PB | 37,047 → 42,648 | +15.1% | 4/4 | 146.4 → 121.8 | +28.2% |
| WriteThrough · 4,096 / 32,768 | Atlas MP | 31,693 → 36,570 | +15.4% | 3/4 | 224.4 → 236.3 | +26.8% |
| WriteThrough · 4,096 / 32,768 | Atlas PB | 29,073 → 34,622 | +19.1% | 4/4 | 248.2 → 243.1 | +26.8% |
| ExplicitFlush · 1 / 1k | SegmentCore MP | 310 → 316 | +2.0% | 4/4 | 3.277 → 3.232 | +0.6% |
| ExplicitFlush · 1 / 1k | SegmentCore PB | 312 → 321 | +3.0% | 3/4 | 3.256 → 3.167 | ≈0% |
| ExplicitFlush · 1 / 1k | Atlas MP | 291 → 298 | +2.4% | 3/4 | 3.273 → 3.206 | -0.2% |
| ExplicitFlush · 1 / 1k | Atlas PB | 290 → 301 | +3.8% | 4/4 | 3.370 → 3.214 | -0.2% |
| ExplicitFlush · 200 / 10k | SegmentCore MP | 21,487 → 22,120 | +2.9% | 3/4 | 23.16 → 23.01 | +3.9% |
| ExplicitFlush · 200 / 10k | SegmentCore PB | 21,558 → 23,463 | +8.8% | 4/4 | 22.07 → 19.25 | +4.6% |
| ExplicitFlush · 200 / 10k | Atlas MP | 15,468 → 16,079 | +3.9% | 3/4 | 22.96 → 23.36 | +4.2% |
| ExplicitFlush · 200 / 10k | Atlas PB | 15,677 → 15,549 | -0.8% | 2/4 | 22.41 → 24.18 | +6.6% |

## Individual updates and deletes

**Median milliseconds per call, 10,000 records, WriteThrough.** The stock runner updates 256 evenly spaced keys, checks the new content after reopening, then deletes them. SQL changes age, content and revision by key. The SQL statements here do not include a stale revision predicate. See the separate revision-checked test for that comparison.

| Operation | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQLite | SQLite Dapper | SQL Server | SQL Server Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Indexed update | 0.2059 | 0.2157 | 0.2020 | 0.2111 | 3.198 | 3.215 | 0.2311 | 0.2182 |
| Delete | 0.1891 | 0.1949 | 0.1960 | 0.1968 | 3.181 | 3.200 | 0.2112 | 0.2125 |
| Exists | 0.0001 | 0.0002 | 0.0003 | 0.0001 | 0.0183 | 0.0195 | 0.1021 | 0.0976 |

## Notifications and the File repository

**200 inserts per call, local subscriptions enabled.** Throughput in objects per second. The last column includes the wait for the final subscriber callback. Event counts and full-object checksums are verified.

| Engine | No listener · new | With listeners · old → new | Delivered · old → new |
| --- | ---: | ---: | ---: |
| SegmentCore MP | 32,422 | 27,537 → 26,829 | 27,444 → 26,741 |
| SegmentCore PB | 33,090 | 26,524 → 27,952 | 26,442 → 27,867 |
| Atlas MP | 21,325 | 18,523 → 17,898 | 18,485 → 17,865 |
| Atlas PB | 19,941 | 19,341 → 18,709 | 19,302 → 18,676 |

**Local features enabled together.** This separate profile uses 200 inserts per call with WriteThrough, envelope encryption, storage events, subscribers, scheduled maintenance, metrics and tracing enabled. The event and telemetry checks run on every trial. Scheduled maintenance being enabled does not imply compaction ran during the timed interval.

| Engine | Writer · old → new | Delivered · old → new |
| --- | ---: | ---: |
| SegmentCore MP | 19,954 → 20,199 | 19,896 → 20,142 |
| SegmentCore PB | 18,481 → 19,206 | 18,427 → 19,157 |
| Atlas MP | 13,819 → 14,829 | 13,786 → 14,802 |
| Atlas PB | 14,559 → 14,405 | 14,525 → 14,373 |

**File · 1,000 records, median milliseconds per call.** The SQL controls here use the same 1,000-record fixture. The larger tables above use different data sizes.

| Operation | File MP | File PB | SQLite | SQLite Dapper | SQL Server | SQL Server Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact | 0.1063 | 0.0951 | 0.0200 | 0.0228 | 0.0978 | 0.1216 |
| Range | 1.884 | 1.762 | 0.1275 | 0.1556 | 0.4071 | 0.5048 |
| Substring | 0.2555 | 0.2415 | 0.1107 | 0.1132 | 2.739 | 2.760 |
| Combined | 6.627 | 6.470 | 0.4132 | 0.5157 | 0.6966 | 0.7755 |
| Indexed update | 5.424 | 5.342 | 3.145 | 3.177 | 0.2178 | 0.2437 |
| Delete | 1.739 | 1.755 | 3.134 | 3.160 | 0.2156 | 0.2049 |

The File MP median for an indexed update moved from 5.48 to 5.42 ms, while the exact lookup moved from 0.1066 to 0.1063 ms. I would keep expectations for File modest. Its indexing change does little to alter the underlying cost of file access.

## Controls and reproducibility

I repeated the 10,000-record read and 200-row insert workloads using the original compiled binaries with just RadixForge.dll replaced. All other files in these two directories matched byte for byte. These controls measure the package in isolation. The regular comparison above uses a normal rebuild for each version.

| Engine | Range · ms | Contains · ms | Combined · ms | 200 inserts · objects/s |
| --- | ---: | ---: | ---: | ---: |
| SegmentCore MP | 1.091 → 1.057 | 0.1441 → 0.1385 | 4.065 → 4.066 | 32,487 → 30,011 |
| SegmentCore PB | 1.052 → 1.057 | 0.1517 → 0.1461 | 3.717 → 3.723 | 31,967 → 29,689 |
| Atlas MP | 1.090 → 1.086 | 0.1391 → 0.1384 | 3.295 → 3.226 | 20,407 → 19,967 |
| Atlas PB | 1.113 → 1.178 | 0.1674 → 0.1916 | 3.283 → 3.433 | 20,847 → 20,041 |

SegmentCore and Atlas both lost throughput at 200 records per call in the four-round DLL-only control. The direction of the read changes varies by engine and serializer. For example, on Atlas PB the 948-row range was 2% faster after a normal rebuild and 5.8% slower with the single DLL change. Avoid attributing a general read improvement to this package.

**Twelve more rounds at 200 per call.** All three builds ran once per round. Each appeared first, second and third four times, with reversed engine order for half the tests. The table gives objects per second. The paired percentages compare each new build with the 1.1.0 run in the same round. These 36 processes are separate from the four-round comparison above. [Every rotation](measurements/radixforge-insert-controls-20261221.csv).

| Engine | 1.1.0 | Rebuild | DLL only | Rebuild · paired | DLL only · paired | Rebuild wins | DLL wins |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| SegmentCore MP | 32,086 | 30,226 | 30,063 | -5.9% | -5.1% | 3/12 | 3/12 |
| SegmentCore PB | 30,431 | 30,831 | 31,961 | -0.6% | +3.1% | 6/12 | 9/12 |
| Atlas MP | 20,364 | 19,734 | 20,032 | -1.3% | -1.6% | 4/12 | 5/12 |
| Atlas PB | 21,626 | 20,472 | 20,525 | -4.9% | -3.5% | 3/12 | 1/12 |

The additional rounds change how I would read the main 200-record result. SegmentCore MP and Atlas PB were slower in nine of twelve normal rebuild pairs. The median paired reductions were 5.9% and 4.9%, and the single-DLL control was slower as well. Atlas MP had a smaller median paired decline of 1.3%. SegmentCore PB split evenly and changed direction between the rebuild and DLL tests. Use 200-record writes as the next profiling target. Do not claim a dependable SegmentCore lead over SQLite at that size.

**Machine load and repeatability.** Three other active local sessions were asked to defer heavy workloads before the full comparison restarted. After native builds finished, consecutive seven-second preflight checks estimated 4.9% and 3.0% CPU, with a zero disk queue. All 32 earlier standard runs and the two initial update runs were excluded before the rerun. Background operating system activity remained possible. The excluded 4,096-record insert series also improved, by 8–20%. The larger gains in the fresh series show why a specific percentage should be quoted with its test conditions.

**Observed run ranges.** The minimum and maximum per-process medians and throughputs show the spread without discarding outliers.

| Engine | Range · ms | Contains · ms | 200 inserts · objects/s | 4,096 inserts · objects/s |
| --- | ---: | ---: | ---: | ---: |
| SegmentCore MP | 1.004–1.071 | 0.1305–0.1479 | 29,660–34,180 | 32,082–55,544 |
| SegmentCore PB | 1.027–1.092 | 0.1482–0.1577 | 31,387–35,971 | 40,539–46,606 |
| Atlas MP | 1.041–1.119 | 0.1371–0.1460 | 19,810–22,687 | 33,612–39,368 |
| Atlas PB | 1.027–1.090 | 0.1460–0.1585 | 16,833–21,065 | 27,405–40,861 |
| SQLite | 1.105–1.171 | 0.9047–0.9281 | 27,488–33,401 | 95,924–110,614 |
| SQLite Dapper | 1.407–1.484 | 0.9190–0.9419 | 26,945–29,839 | 66,431–93,746 |
| SQL Server | 1.654–1.839 | 23.62–24.15 | 8,556–9,516 | — |
| SQL Server Dapper | 1.379–1.439 | 23.62–24.16 | 3,725–4,434 | — |
| SQL bulk copy | — | — | 4,203–23,521 | 48,362–52,957 |

### Run details

- Windows 10 build 19045, 32 logical processors, .NET SDK 10.0.403, .NET runtime 10.0.14, workstation GC. SQLite 3.53.4, Microsoft.Data.Sqlite 10.0.12, SQL Server Developer 16.0.1000.6, Microsoft.Data.SqlClient 7.1.1 and Dapper 2.1.89.
- 104 regular processes, 40 supplemental processes plus 8 additional SQL Server checks and 36 insert repeats. 1,400,400 measured calls across all adapters, including diagnostic calls. The main test used four matched rounds. I alternated build order, reversed regular adapter order in rounds 2 and 3 and preserved every completed measurement. P50 and p95 use nearest rank in each process. The displayed value is the median of the process statistics. In the 12-round repeat, the median paired percentage can differ from the percentage change between the two throughput medians. The SQL controls appear in each build's run and are pooled at the process level. The update fixture runs each SQL control once per round. Timing differences of a few percent can reflect ordinary variation.
- Both versions use the same InterfaceDB source, standard indexes, eight key prefixes, metadata-only caching, local repositories and the same durability per profile. The regular tests leave optional features off except where specified. The separate InterfaceDB update fixture uses MessagePack, ExplicitFlush and a fixed 32,768-key corpus. It uses 960 read warm-ups and 320 timed reads, 384 warm-ups and 512 timed calls for groups of 64, 32 and 160 for single updates, then 6 and 16 for groups of 2,048.
- No background substring compaction was enabled. [InterfaceDB controls the compaction threshold](../src/InterfaceDB.Core/Indexes/SearchIndexStructures.cs) to support catalog loading. The package update keeps existing repository settings. Allocation is managed bytes per call, including process activity during timing. It cannot establish peak resident memory or SQL Server memory use.
- [RadixForge 1.2.0](https://www.nuget.org/packages/RadixForge/1.2.0) came from NuGet.org, commit d25ce78. SHA-256 of the tested 1.2.0 assembly was 30552BA17C42048AB7ADD650C6E3AC49229C8FE403DE9AA6532293C364671477. The 1.1.0 assembly was 8760DB1BBBD0B9B3F60093BD45D4CFA8ABB6A275509C36E372BF6D09F50F3BFA.
- Local tests used the changed-area selector. CI and the package workflow keep unfiltered suites. The final local selection passed 159 Core, 9 SegmentCore and 8 Atlas tests with zero skips, including the long-string replacement and compaction regression. The test inventory verified 14 standard projects and three container projects. The full release suite was outside this local run.

### Repeating the main SQL comparison

Use an isolated benchmark database with delayed durability disabled. Build the same source twice with RadixForge 1.1.0 and 1.2.0 respectively. Run each command in its build directory with a different output name per run. Add the reverse-order flag in the middle two rounds. The example uses the [existing comparison protocol](benchmark-profiles-20261213.md).

```powershell
$common = @('--sql-comparison','--cache=MetadataOnly','--compare-serializers',
  '--key-prefixes=8','--indexes=standard','--skip-file','--include-atlas',
  '--segment-durability=WriteThrough','--features=none','--include-sqlserver')
$runner = 'StorageBenchmarks.Transactions.dll'
dotnet $runner @common --include-sqlserver-dapper --records=10000 --iterations=45 --mutation-limit=256 --seed-batch=200 --warmup-ms=3000 --read-probes --measure-snapshot --compare-ordinal-strings --output=reads.json
dotnet $runner @common --include-sqlserver-dapper --records=10000 --insert-batch=200 --sql-bulk-copy --output=insert200.json
dotnet $runner @common --records=32768 --insert-batch=4096 --sql-bulk-copy --output=insert4096.json
```
