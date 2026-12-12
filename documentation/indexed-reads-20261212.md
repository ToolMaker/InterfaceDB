# Indexed reads on SegmentCore and Atlas compared with SQL

12 December 2026 · Windows Release build · InterfaceDB development snapshot

[Latest results](#latest-full-object-results) · [Baseline changes](#what-changed-against-the-baseline) · [SQL](#complete-object-comparison-with-sql) · [Caching and concurrency](#retained-objects-and-concurrent-readers) · [Index modes](#segmentcore-primary-index-at-100000-records) · [Four readers](#four-readers-compared-with-sql) · [File and TCP](#file-tcp-and-the-two-serializers) · [Writes](#durability-writes-and-reopening) · [Verification](#method-and-verification)

The optimized build is `f77a032`. The [latest measurements](#checks-after-the-weak-cache-fix) cover the final code including the concurrency fix in `83d4586`. This opening summary describes the paired optimization study.

**The combined filter improved at every size in the main comparison.** Filtering students aged 40 or older took 9–23% less time in all twelve comparisons of dataset size, log engine and serializer. Prefix and suffix searches at 100,000 rows took 50–69% less time. Exact-ID results were mostly stable.

**How we compare with SQL.** With metadata-only caching, both InterfaceDB engines and both formats returned all six query shapes faster than SQL Server with Dapper at 10,000 records by median time. At 50,000 and 100,000 they led in four of six. Dapper remained ahead for the age range and the combined filter. The closest 100,000-row combined result was Atlas Protobuf at 61.83 ms versus Dapper at 61.24 ms. The latency difference is small. The respective p95s of 113.03 and 68.55 ms favor Dapper. SQLite's prefix query remained very fast.

**How caching changes the result.** Retaining committed objects and running server garbage collection lowered the broad-query medians substantially in this environment. That costs memory and occasionally produces long pauses. The [longer repeat](#longer-repeat-with-cached-objects) shows how often the combined query exceeded 100 ms. Neither cache policy nor GC settings changed by default.

## Checks after the weak cache fix

While testing concurrent reads we found a race in the existing weak-reference lookup. A reader could fetch a reference twice, losing it between the checks, or clear a newer value installed after a cache miss. We now read each reference once. Built-in envelopes clear only the expired reference they observed. Custom envelopes own the cleanup of their expired references. Misses still trigger a reload. The public API, files and wire formats stay the same.

Two deterministic regression tests failed against the earlier implementation. Both passed after the fix, as did a third covering the built-in atomic update. An eight-worker stress test saw three `NullReferenceException` failures per 800,000 lookups on each of the two earlier builds. It saw zero exceptions and zero unexpected hits in 2.4 million lookups on the fixed build. That test forces expired references. It does not estimate an application failure rate.

### Latest full-object results

These are separate measurements after the fix. We kept the benchmark executable and all DLLs except `Idb.Libraries` identical to the optimized build. The follow-up used 33 more processes, including 29 with the fix and four with the preceding optimized library. The three main sizes each have three runs of the fixed build with fresh SQL results. Comparing these medians to the original baseline gives context. The [original paired comparison](#what-changed-against-the-baseline) below isolates the performance work more closely.

The repeat confirmed the split against SQL Server with Dapper. Each engine and serializer led on all six searches at 10k and on four at 50k and 100k. Dapper was faster for both the age range and the combined search at the larger sizes. At 100k the closest combined result was 61.01 ms for Atlas Protobuf against 60.72 ms for Dapper. Dapper won all three process comparisons. Its p95 was 70.51 ms against 117.55 ms for Atlas. SQLite was fastest on the prefix search at all three sizes.

Comparing these later runs to the earlier baseline, 55 of 72 medians were lower. Three were higher by more than 5%, all on Atlas MessagePack. The 100k age range rose from 26.66 to 28.69 ms, the 10k substring search from 0.134 to 0.152 ms, and the 50k exact query from 7.9 to 8.3 µs. The longer [paired range check](#all-main-queries-with-higher-median-times) went in the other direction. These figures show the sensitivity of short tests to timing and process order.

The next tables give elapsed milliseconds. MP means MessagePack and PB means Protobuf. The SQL Server Dapper column uses the same six selected fields as the direct reader. All SQL columns include object creation. A p95 with 15 calls is the slowest call in that process. The rows below use the median across three processes.

| Dataset · search | Matches | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10k · Exact ID | 1 | 0.0084 | 0.0084 | 0.0084 | 0.0082 | 0.108 | 0.0922 | 0.0198 | 0.0226 |
| 10k · Age ≥ 75 | 948 | 1.02 | 1.10 | 1.17 | 1.05 | 1.72 | 1.35 | 1.14 | 1.44 |
| 10k · Student and age ≥ 40 | 3,251 | 3.87 | 3.81 | 3.27 | 3.29 | 4.43 | 3.97 | 4.00 | 4.97 |
| 10k · Prefix | 1,000 | 1.57 | 1.49 | 1.46 | 1.48 | 3.54 | 3.34 | 1.12 | 1.42 |
| 10k · Suffix | 20 | 0.188 | 0.188 | 0.191 | 0.208 | 16.15 | 16.19 | 1.02 | 1.04 |
| 10k · Substring | 39 | 0.138 | 0.152 | 0.152 | 0.152 | 24.12 | 24.07 | 0.914 | 0.927 |
| 50k · Exact ID | 1 | 0.0085 | 0.0086 | 0.0083 | 0.0082 | 0.0989 | 0.0945 | 0.0205 | 0.0226 |
| 50k · Age ≥ 75 | 4,758 | 9.31 | 8.26 | 8.59 | 7.11 | 8.04 | 6.40 | 18.65 | 20.25 |
| 50k · Student and age ≥ 40 | 16,266 | 38.45 | 36.88 | 34.09 | 31.55 | 29.25 | 28.63 | 72.66 | 81.02 |
| 50k · Prefix | 1,000 | 2.58 | 2.31 | 2.23 | 2.53 | 13.03 | 12.78 | 1.10 | 1.41 |
| 50k · Suffix | 96 | 1.42 | 1.36 | 1.27 | 1.26 | 80.30 | 80.68 | 8.00 | 7.98 |
| 50k · Substring | 195 | 0.634 | 0.581 | 0.491 | 0.436 | 120.57 | 120.62 | 7.39 | 7.37 |
| 100k · Exact ID | 1 | 0.0118 | 0.0118 | 0.0084 | 0.0090 | 0.0959 | 0.0970 | 0.0203 | 0.0227 |
| 100k · Age ≥ 75 | 9,522 | 34.76 | 34.70 | 28.69 | 27.91 | 20.19 | 13.60 | 42.19 | 47.58 |
| 100k · Student and age ≥ 40 | 32,534 | 82.95 | 77.19 | 67.85 | 61.01 | 63.69 | 60.72 | 158.40 | 167.72 |
| 100k · Prefix | 1,000 | 4.13 | 4.50 | 3.48 | 3.67 | 25.01 | 25.03 | 1.10 | 1.40 |
| 100k · Suffix | 192 | 3.91 | 3.89 | 2.61 | 2.58 | 160.54 | 160.42 | 16.51 | 16.52 |
| 100k · Substring | 390 | 2.41 | 2.37 | 1.01 | 0.839 | 242.40 | 240.29 | 15.31 | 15.34 |

#### Tail latency at 100,000 records

| 100k search | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact ID | 0.378 | 0.0155 | 0.0116 | 0.0124 | 0.160 | 0.144 | 0.0274 | 0.0284 |
| Age ≥ 75 | 54.82 | 49.58 | 47.45 | 40.32 | 36.41 | 34.65 | 52.86 | 57.71 |
| Student and age ≥ 40 | 131.88 | 127.80 | 123.28 | 117.55 | 74.96 | 70.51 | 168.53 | 183.75 |
| Prefix | 11.44 | 13.16 | 10.56 | 9.77 | 32.35 | 29.35 | 6.52 | 7.32 |
| Suffix | 4.32 | 4.24 | 2.97 | 2.89 | 162.61 | 161.91 | 17.95 | 16.69 |
| Substring | 3.06 | 5.00 | 1.27 | 1.52 | 243.62 | 241.12 | 15.73 | 15.90 |

#### With the complete object set retained

The query returns all 32,534 matching objects from 100k rows. Each engine and format had 240 timed searches in two processes with four requested GC heaps. The object cache was enabled on InterfaceDB. SQL used the same provider settings as in the main comparison. The memory column covers managed allocations in the benchmark process.

| Provider | p50 | p95 | Maximum | Over 100 ms | Managed MB per call |
| --- | ---: | ---: | ---: | ---: | ---: |
| SegmentCore MP | 26.47 | 36.44 | 295.38 | 8 | 27.84 |
| SegmentCore PB | 24.75 | 32.54 | 297.57 | 5 | 24.33 |
| Atlas MP | 26.05 | 33.93 | 289.91 | 8 | 27.84 |
| Atlas PB | 25.00 | 37.72 | 326.94 | 8 | 24.33 |
| SQL Server | 43.57 | 48.08 | 327.02 | 6 | 18.67 |
| SQL Server Dapper | 38.28 | 41.97 | 4,884.72 | 3 | 12.82 |
| SQLite | 141.19 | 146.40 | 320.89 | 240 | 11.20 |
| SQLite Dapper | 152.20 | 159.02 | 426.75 | 240 | 12.76 |

The four InterfaceDB medians were 31–35% below Dapper in this retained-cache workload. Each call still allocated about twice as many managed bytes as Dapper. Peak working set across all engines in the two benchmark processes was 3.63–4.13 GB. Some InterfaceDB calls took close to 300 ms. A Dapper call took 4,885 ms and remains in the results. Its cause is unknown. Each of the two processes had a lower median for each InterfaceDB configuration than for Dapper, even in the run without that outlier.

#### File, TCP and serializer checks

Times for encoding and decoding cover the entire group of 128 records. The single object and page over TCP use a persistent authenticated loopback connection. The typed TCP repository opens a session per operation. File uses 4,000 source records. These timings come from the two repeats after the fix.

| Workload | Unit | Rows | MP p50 | MP p95 | PB p50 | PB p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Codec · short · Encode 128 records | µs | 128 | 49.00 | 52.90 | 84.90 | 89.85 |
| Codec · short · Decode 128 records | µs | 128 | 66.10 | 71.30 | 92.75 | 96.60 |
| Codec · 4 KiB · Encode 128 records | µs | 128 | 150.95 | 218.55 | 217.40 | 287.45 |
| Codec · 4 KiB · Decode 128 records | µs | 128 | 173.45 | 240.90 | 176.65 | 232.80 |
| Encoded store · TLS · TLS read · object | µs | 1 | 60.50 | 79.60 | 62.25 | 86.50 |
| Encoded store · TLS · TLS page · 128 objects | µs | 128 | 590.90 | 684.65 | 592.50 | 686.50 |
| Typed TCP · Exact ID | ms | 1 | 15.97 | 19.36 | 15.49 | 18.49 |
| Typed TCP · Age ≥ 75 | ms | 48 | 16.34 | 17.40 | 15.88 | 17.59 |
| File · 4,000 · Student and age ≥ 40 | ms | 1296 | 26.17 | 29.54 | 25.83 | 29.30 |
| File · 4,000 strong · Student and age ≥ 40 | ms | 1296 | 1.39 | 2.22 | 1.80 | 2.83 |

MessagePack took 66.10 µs to decode 128 short records against 92.75 µs for Protobuf, about 29% less time. The Protobuf envelope averaged 154 bytes against 271 bytes for MessagePack. With a 4 KiB payload each decoder led once. On the typed TCP path setup and repository work were much larger than the isolated codec difference. Switching serializers for speed alone would be hard to justify. The File workload benefited most when committed objects were retained.

### SegmentCore primary index at 100,000 records

SegmentCore's default `Automatic` mode builds a paged locator map from 100,000 checkpoint entries. A valid map allows the engine to resolve physical record addresses on demand. In `Resident` mode it materializes the locator index in memory. This is separate from caching user objects. Both configurations below use metadata-only object caching and the final build.

These eight query-only processes compare four pairs of index settings. Each pair uses the same serializer order. The process order is reversed in the middle two pairs and the serializer order reverses on even pairs. Each search has 60 calls per process. The 500 batches each have 200 records. Reopen has one observation per process, so its p50 and p95 are the same. Times are in milliseconds. A negative change favors `Resident`.

| Format | Work | Auto p50 | Resident p50 | Change | Resident wins | Auto p95 | Resident p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| MP | Reopen | 2,323.35 | 2,350.09 | +1.2% | 1 / 4 | 2,323.35 | 2,350.09 |
| PB | Reopen | 2,407.55 | 2,381.50 | -1.1% | 2 / 4 | 2,407.55 | 2,381.50 |
| MP | Seed 200 records | 3.37 | 3.44 | +2.1% | 2 / 4 | 23.80 | 22.35 |
| PB | Seed 200 records | 3.47 | 3.53 | +1.9% | 3 / 4 | 24.00 | 21.24 |
| MP | Exact ID | 0.0109 | 0.0088 | -19.6% | 4 / 4 | 0.0135 | 0.0142 |
| PB | Exact ID | 0.0112 | 0.0086 | -23.7% | 4 / 4 | 0.0134 | 0.0102 |
| MP | Age ≥ 75 | 34.39 | 26.70 | -22.4% | 4 / 4 | 49.44 | 41.69 |
| PB | Age ≥ 75 | 29.65 | 28.30 | -4.6% | 4 / 4 | 45.02 | 39.48 |
| MP | Student and age ≥ 40 | 82.86 | 73.62 | -11.2% | 4 / 4 | 132.52 | 123.59 |
| PB | Student and age ≥ 40 | 79.09 | 71.41 | -9.7% | 4 / 4 | 128.30 | 120.72 |
| MP | Prefix | 3.91 | 4.44 | +13.6% | 1 / 4 | 4.94 | 5.29 |
| PB | Prefix | 4.08 | 4.40 | +7.7% | 1 / 4 | 6.39 | 5.16 |
| MP | Suffix | 3.75 | 3.13 | -16.7% | 4 / 4 | 4.01 | 3.40 |
| PB | Suffix | 3.65 | 3.03 | -17.0% | 4 / 4 | 3.91 | 3.34 |
| MP | Substring | 2.31 | 1.20 | -48.0% | 4 / 4 | 2.63 | 1.40 |
| PB | Substring | 2.11 | 1.07 | -49.2% | 4 / 4 | 2.39 | 1.33 |

| Format | MB allocated on reopen | MB on disk | Mode | Median process peak MB | Peak range MB |
| --- | ---: | ---: | ---: | ---: | ---: |
| MessagePack | 536.79 | 72.66 | Automatic | 923.23 | 850.82–957.73 |
| MessagePack | 517.02 | 70.26 | Resident | 931.12 | 860.90–955.13 |
| Protobuf | 536.30 | 61.86 | Automatic | 923.23 | 850.82–957.73 |
| Protobuf | 516.54 | 59.46 | Resident | 931.12 | 860.90–955.13 |

Peak working set covers both serializers together in each process and includes startup, validation and the workload. It is repeated for each format. Reopen allocation is the cumulative amount allocated during the call. Neither measurement isolates the live locator data structure. File sizes include the checkpoint and all records. The comparisons use decimal MB.

Resident lowered median time in every pair on five of six searches for both serializers. The combined search fell by 11.2% with MessagePack and 9.7% with Protobuf. Prefix searches were 13.6% and 7.7% slower respectively. The two process peak ranges overlap. Reopen times moved by about 1% and seed batch medians rose by about 2%. Consider testing Resident when most work is point reads or range queries and there is room to keep the index in memory. Leave Automatic in place when memory is constrained or the dataset will grow. We kept the default unchanged.

### Four readers compared with SQL

We ran the fixed libraries and all four SQL adapters together in six more processes with workstation GC and metadata-only object caching. Each size uses three processes with the middle one reversing engine order. Each timed group starts four queries on the same dataset and waits for all four. Times include scheduling, materialization and validation. The row counts add all four results. There were 50 groups per shape per process at 10k and 30 at 50k.

At both sizes, all four InterfaceDB combinations led SQL Server with Dapper on exact ID, prefix, suffix and substring. Dapper led on age range and the combined search. At 50k Dapper completed the four combined queries in 64.68 ms versus 85.43–91.74 ms for Atlas and 94.96–99.63 ms for SegmentCore. SQLite retained the fastest prefix result. The SQL fixture lacks dedicated suffix and substring indexes. This test covers four readers in one application process.

The following table shows p50 in milliseconds per group.

| Dataset · query | Total rows | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10k · Exact ID | 4 | 0.0407 | 0.0380 | 0.0402 | 0.0402 | 0.143 | 0.154 | 0.158 | 0.135 |
| 10k · Age ≥ 75 | 3,792 | 1.71 | 1.79 | 1.98 | 1.68 | 1.88 | 1.63 | 2.92 | 3.10 |
| 10k · Student and age ≥ 40 | 13,004 | 12.61 | 10.28 | 10.14 | 9.17 | 6.93 | 5.83 | 20.25 | 21.16 |
| 10k · Prefix | 4,000 | 2.19 | 2.21 | 1.94 | 1.93 | 3.83 | 3.62 | 2.12 | 1.92 |
| 10k · Suffix | 80 | 0.296 | 0.301 | 0.237 | 0.257 | 16.52 | 16.50 | 4.43 | 4.46 |
| 10k · Substring | 156 | 0.312 | 0.311 | 0.233 | 0.244 | 24.90 | 24.79 | 4.04 | 4.10 |
| 50k · Exact ID | 4 | 0.0385 | 0.0437 | 0.0363 | 0.0420 | 0.157 | 0.162 | 0.155 | 0.145 |
| 50k · Age ≥ 75 | 19,032 | 27.32 | 24.56 | 32.38 | 27.06 | 14.57 | 10.64 | 62.21 | 56.63 |
| 50k · Student and age ≥ 40 | 65,064 | 94.96 | 99.63 | 91.74 | 85.43 | 65.72 | 64.68 | 452.09 | 504.57 |
| 50k · Prefix | 4,000 | 3.64 | 3.65 | 3.93 | 3.71 | 14.08 | 13.79 | 2.05 | 1.93 |
| 50k · Suffix | 384 | 2.66 | 2.53 | 1.99 | 1.82 | 82.16 | 81.46 | 34.07 | 33.67 |
| 50k · Substring | 780 | 0.963 | 0.824 | 1.14 | 0.880 | 122.69 | 122.85 | 32.00 | 32.06 |

The following table shows p95 in milliseconds per group.

| Dataset · query | Total rows | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10k · Exact ID | 4 | 0.0590 | 0.0594 | 0.0569 | 0.0626 | 0.360 | 0.334 | 0.209 | 0.179 |
| 10k · Age ≥ 75 | 3,792 | 5.62 | 4.11 | 4.34 | 3.88 | 2.92 | 2.75 | 3.49 | 4.12 |
| 10k · Student and age ≥ 40 | 13,004 | 21.75 | 18.35 | 18.81 | 19.53 | 8.90 | 8.62 | 22.35 | 23.82 |
| 10k · Prefix | 4,000 | 4.15 | 4.17 | 3.86 | 4.12 | 4.84 | 4.78 | 2.70 | 3.08 |
| 10k · Suffix | 80 | 0.344 | 0.415 | 0.291 | 0.305 | 22.78 | 22.85 | 4.67 | 4.62 |
| 10k · Substring | 156 | 0.362 | 0.366 | 0.277 | 0.298 | 31.03 | 31.99 | 4.15 | 4.30 |
| 50k · Exact ID | 4 | 0.0741 | 0.0613 | 0.0621 | 0.0628 | 2.21 | 0.363 | 0.202 | 0.202 |
| 50k · Age ≥ 75 | 19,032 | 41.65 | 35.00 | 43.07 | 37.00 | 19.77 | 13.68 | 81.61 | 84.48 |
| 50k · Student and age ≥ 40 | 65,064 | 119.49 | 114.53 | 118.62 | 105.06 | 77.13 | 73.49 | 471.93 | 535.91 |
| 50k · Prefix | 4,000 | 8.78 | 6.81 | 9.98 | 7.29 | 14.90 | 15.24 | 2.64 | 3.11 |
| 50k · Suffix | 384 | 3.10 | 2.84 | 2.49 | 2.37 | 88.31 | 88.04 | 34.74 | 35.03 |
| 50k · Substring | 780 | 1.90 | 1.56 | 2.29 | 1.94 | 126.67 | 141.30 | 33.11 | 33.30 |

### Checking for a performance cost of the cache fix

Here we ran the preceding optimized build again, alternating the order with the fixed build. Each workload covers six searches on each engine with each serializer. The change columns show the median of the changes in p50 per comparison. A change counts as faster or slower if it reached 5% overall and moved in that direction in both pairs. Negative is faster.

| Workload | Median change | Faster | Small or mixed | Slower | Range change | Combined change |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| StrongObject · 10k | -0.1% | 5 | 19 | 0 | -0.1% | -0.5% |
| WeakObject · 10k | -0.4% | 3 | 20 | 1 | -0.4% | -0.4% |
| Four readers · 50k | +0.9% | 0 | 19 | 5 | +3.3% | -1.1% |

Six cells met that slowdown rule. We tested them again with all three builds in 36 additional processes. The six rounds include every possible build order. Each build runs twice in each position and the engine order alternates. The weak-cache suffix check uses 256 calls per run at 10k. The table shows the flagged SegmentCore Protobuf result. The other five results measure 40 groups of four simultaneous queries per run over 50k. Times are p50 in milliseconds, including waiting for the last reader.

| Engine | Operation | First two pairs | Baseline | Optimized | Fixed | vs. baseline | vs. optimized | Slower than optimized / 6 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| SegmentCore PB | Suffix | +14.9% | 0.148 | 0.122 | 0.121 | -18.2% | -1.0% | 1 |
| SegmentCore PB | Exact ID × 4 | +14.3% | 0.0400 | 0.0406 | 0.0444 | +11.0% | +9.4% | 4 |
| Atlas PB | Age ≥ 75 × 4 | +10.2% | 28.67 | 27.10 | 27.25 | -4.9% | +0.6% | 3 |
| Atlas MP | Student and age ≥ 40 × 4 | +9.1% | 92.24 | 87.98 | 92.49 | +0.3% | +5.1% | 4 |
| SegmentCore MP | Prefix × 4 | +14.6% | 6.81 | 3.69 | 4.15 | -39.1% | +12.4% | 5 |
| SegmentCore PB | Suffix × 4 | +7.4% | 3.82 | 2.43 | 2.44 | -36.2% | +0.2% | 4 |

The initial 14.9% weak-cache slowdown did not repeat. Over six cycles the fixed build was 1.0% quicker than the preceding build on that case. With four readers, 21 of 24 medians were lower than the original baseline. The three higher medians were SegmentCore Protobuf exact lookup (+11.0%, or 4.4 µs per group), Atlas MessagePack combined (+0.3%) and Atlas MessagePack substring (+0.2%). Against the optimization build alone, 12 medians were lower and 12 higher. SegmentCore MessagePack prefix was 12.4% slower after the fix, although it was still 39.1% quicker than baseline. No case was slower in all six cycles. The weak-reference fix is retained for correctness.

The performance comparison that follows uses the original paired optimization measurements, before the weak-reference fix. This keeps the initial comparison reproducible.

## What the numbers mean

- The baseline was commit `69292eb978ca0508a1b23b33bef02680208d2290`, the result of the previous serializer study. The same Release benchmark executable loaded either the original or candidate libraries. The optimization changes affect indexing, bulk cache access and the Windows SegmentCore batch reader. The codecs, storage formats and write protocol are unchanged.
- The main comparison uses three process pairs at each of 10k, 50k and 100k rows. Most other cases use two pairs. The longer Atlas checks use three or four, and the targeted Protobuf seed and reopen check uses six. Process order alternates and the comparison runner reverses engine order on even pairs. Every run is retained.
- Time is **milliseconds per operation** unless stated. We take the median of per-process medians. Time change is (after ÷ before − 1) × 100. Negative is faster. The p95 column is the median of the individual process p95s. With 15 or 16 calls, the nearest-rank p95 is the slowest call in that process. Short samples give weak tail estimates.
- The main results use metadata-only caching. Each search reads complete records. Both direct SQL readers and Dapper materialize all six fields, including revision. Enumeration, construction, and a count and checksum covering those fields are timed. Separate checks compare each full snapshot to the expected keys and values after insert, reopen, update and delete for the mutation runs. Query-only cases also reopen and verify.
- SQL has the primary key, age, role plus age, and name indexes. The runner checks SQLite's range and prefix plans. InterfaceDB has opt-in suffix and substring indexes in this fixture. SQL has no matching reverse-text or substring index here. The default prefix and suffix use current culture for InterfaceDB and the dataset is ASCII. Results can change with the indexes, data distribution or collation.
- MessagePack (MP) and Protobuf (PB) share the same six-field model and indexes. A fresh editable object is returned to each reader. Only a completed save publishes an edit. Identity, revision checks, encryption context, cancellation and the full predicate remain in the path.

## What changed against the baseline

Of 72 searches, **61 had a lower median**, 3 tied and 8 had a higher median. A consistent improvement requires at least 5% lower median time and a lower p50 in every pair. The inverse defines a consistent slowdown. This descriptive rule gives **43 improvements, 29 small or mixed results and 0 consistent slowdowns**. Each shape has equal weight. These counts do not predict application throughput.

The last three columns give the median change across the four engine and format combinations at each size.

| Query | Consistent improvement | Small or mixed | Consistent slowdown | 10k | 50k | 100k |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact ID | 0 | 12 | 0 | +0.0% | -0.6% | -1.8% |
| Age ≥ 75 | 9 | 3 | 0 | -6.9% | -12.0% | -8.8% |
| Student and age ≥ 40 | 12 | 0 | 0 | -20.1% | -14.3% | -16.1% |
| Prefix | 10 | 2 | 0 | -10.9% | -62.8% | -65.2% |
| Suffix | 11 | 1 | 0 | -12.4% | -56.1% | -54.5% |
| Substring | 1 | 11 | 0 | -1.3% | -0.8% | -0.5% |

### All main queries with higher median times

| Series | Engine | Operation | Before | After | Time change | Slower pairs |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 100k | Atlas MP | Exact ID | 0.0085 | 0.0099 | +16.5% | 2/3 |
| 100k | Atlas MP | Age ≥ 75 | 26.66 | 28.84 | +8.2% | 2/3 |
| 100k | Atlas MP | Substring | 1.01 | 1.05 | +3.4% | 2/3 |
| 10k | Atlas MP | Substring | 0.134 | 0.137 | +2.2% | 2/3 |
| 100k | Atlas PB | Substring | 0.820 | 0.835 | +1.8% | 3/3 |
| 10k | Atlas PB | Exact ID | 0.0082 | 0.0083 | +1.2% | 1/3 |
| 50k | Atlas PB | Exact ID | 0.0083 | 0.0084 | +1.2% | 2/3 |
| 10k | SegmentCore PB | Prefix | 1.79 | 1.80 | +0.3% | 2/3 |

The Atlas MessagePack age range at 100k went from 26.66 to 28.84 ms. The exact lookup moved from 8.5 to 9.9 microseconds. The dedicated repeats below hold the size, key distribution, object model, serializer and cache policy fixed and isolate the selected query from the rest of the SQL matrix. Both original observations remain in the results.

| Operation | MP before | MP after | MP p95 | PB before | PB after | PB p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Age ≥ 75 | 28.77 | 25.16 | 41.26 | 24.28 | 22.26 | 38.52 |

The age-range repeat used 160 timed calls per process in four matched pairs. The exact-ID repeat used 2,000 calls in three pairs. The unit in both tables is milliseconds.

| Operation | MP before | MP after | MP p95 | PB before | PB after | PB p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact ID | 0.0109 | 0.0100 | 0.0107 | 0.0075 | 0.0078 | 0.0089 |

The longer range check favored the new code in all four pairs, by 12.5% for MessagePack and 8.3% for Protobuf overall. The exact-ID check had no clear winner. Atlas MessagePack moved faster in one of three matched pairs, even though its overall median was lower. With Protobuf the median rose from 7.5 to 7.8 microseconds. Equal decimal values are ties at the timer's recorded resolution.

### Broad queries before and after

| Series | Operation | Engine | Before | After | Time change | Before p95 | After p95 | Allocation change | Faster pairs |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10k | Age ≥ 75 | SegmentCore MP | 1.14 | 1.05 | -8.1% | 1.92 | 1.64 | -1.7% | 3/3 |
| 10k | Age ≥ 75 | SegmentCore PB | 1.11 | 1.06 | -4.2% | 1.97 | 1.67 | -1.9% | 3/3 |
| 10k | Age ≥ 75 | Atlas MP | 1.21 | 1.11 | -8.3% | 1.90 | 2.00 | -1.7% | 3/3 |
| 10k | Age ≥ 75 | Atlas PB | 1.15 | 1.09 | -5.7% | 1.97 | 2.12 | -1.9% | 3/3 |
| 10k | Student and age ≥ 40 | SegmentCore MP | 5.18 | 3.97 | -23.2% | 6.52 | 5.34 | -6.1% | 3/3 |
| 10k | Student and age ≥ 40 | SegmentCore PB | 4.77 | 3.86 | -19.1% | 6.20 | 5.33 | -6.8% | 3/3 |
| 10k | Student and age ≥ 40 | Atlas MP | 4.05 | 3.19 | -21.2% | 5.52 | 4.77 | -6.0% | 3/3 |
| 10k | Student and age ≥ 40 | Atlas PB | 3.92 | 3.23 | -17.8% | 5.52 | 4.72 | -6.8% | 3/3 |
| 50k | Age ≥ 75 | SegmentCore MP | 9.64 | 8.47 | -12.1% | 11.47 | 10.07 | -1.7% | 3/3 |
| 50k | Age ≥ 75 | SegmentCore PB | 9.02 | 7.95 | -11.9% | 11.12 | 10.39 | -2.0% | 3/3 |
| 50k | Age ≥ 75 | Atlas MP | 9.13 | 7.78 | -14.8% | 10.52 | 9.95 | -1.7% | 3/3 |
| 50k | Age ≥ 75 | Atlas PB | 7.75 | 6.87 | -11.4% | 10.01 | 9.12 | -2.0% | 3/3 |
| 50k | Student and age ≥ 40 | SegmentCore MP | 44.35 | 36.80 | -17.0% | 66.48 | 58.50 | -6.3% | 3/3 |
| 50k | Student and age ≥ 40 | SegmentCore PB | 41.08 | 37.36 | -9.0% | 63.74 | 58.99 | -7.1% | 3/3 |
| 50k | Student and age ≥ 40 | Atlas MP | 39.47 | 34.93 | -11.5% | 61.34 | 64.43 | -6.3% | 3/3 |
| 50k | Student and age ≥ 40 | Atlas PB | 39.45 | 30.97 | -21.5% | 60.73 | 53.24 | -7.0% | 3/3 |
| 100k | Age ≥ 75 | SegmentCore MP | 43.79 | 34.71 | -20.7% | 59.99 | 51.73 | -1.7% | 3/3 |
| 100k | Age ≥ 75 | SegmentCore PB | 37.64 | 34.96 | -7.1% | 53.33 | 52.69 | -2.0% | 3/3 |
| 100k | Age ≥ 75 | Atlas MP | 26.66 | 28.84 | +8.2% | 43.84 | 41.81 | -1.7% | 1/3 |
| 100k | Age ≥ 75 | Atlas PB | 29.88 | 26.73 | -10.5% | 44.87 | 38.65 | -1.9% | 2/3 |
| 100k | Student and age ≥ 40 | SegmentCore MP | 97.85 | 83.62 | -14.6% | 159.69 | 137.69 | -6.5% | 3/3 |
| 100k | Student and age ≥ 40 | SegmentCore PB | 94.62 | 79.27 | -16.2% | 144.52 | 128.91 | -7.3% | 3/3 |
| 100k | Student and age ≥ 40 | Atlas MP | 79.67 | 66.92 | -16.0% | 134.59 | 117.98 | -6.4% | 3/3 |
| 100k | Student and age ≥ 40 | Atlas PB | 74.13 | 61.83 | -16.6% | 127.96 | 113.03 | -7.2% | 3/3 |

### Text queries before and after

Each cell gives baseline → candidate time. Only the 50k and 100k datasets in the main comparison fall within the bounded parallel text scan. Substring searches use their own existing index.

| Series | Operation | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB |
| --- | ---: | ---: | ---: | ---: | ---: |
| 10k | Prefix | 1.76 → 1.54 | 1.79 → 1.80 | 1.50 → 1.36 | 1.67 → 1.38 |
| 10k | Suffix | 0.222 → 0.193 | 0.232 → 0.204 | 0.208 → 0.185 | 0.237 → 0.193 |
| 10k | Substring | 0.136 → 0.133 | 0.151 → 0.150 | 0.134 → 0.137 | 0.156 → 0.153 |
| 50k | Prefix | 6.42 → 2.24 | 6.85 → 2.48 | 5.12 → 2.43 | 6.59 → 2.51 |
| 50k | Suffix | 3.09 → 1.26 | 2.99 → 1.41 | 2.57 → 1.24 | 3.06 → 1.20 |
| 50k | Substring | 0.620 → 0.613 | 0.557 → 0.554 | 0.484 → 0.474 | 0.432 → 0.430 |
| 100k | Prefix | 10.18 → 4.06 | 12.45 → 3.94 | 11.46 → 3.51 | 11.20 → 4.26 |
| 100k | Suffix | 7.49 → 3.77 | 7.90 → 3.67 | 6.53 → 2.68 | 6.31 → 2.81 |
| 100k | Substring | 2.62 → 2.23 | 2.35 → 2.29 | 1.01 → 1.05 | 0.820 → 0.835 |

### Managed allocations at 100,000 records

Managed bytes cover the client process during the timed calls. Normalizing by returned objects includes the fixed cost of the query. Database server memory and native allocations are separate. MB uses decimal units.

| Query | Provider | Before MB | After MB | Change | Bytes per object |
| --- | ---: | ---: | ---: | ---: | ---: |
| Age ≥ 75 | SegmentCore MP | 8.58 | 8.43 | -1.7% | 885 |
| Age ≥ 75 | SegmentCore PB | 7.55 | 7.40 | -2.0% | 777 |
| Age ≥ 75 | Atlas MP | 8.66 | 8.51 | -1.7% | 894 |
| Age ≥ 75 | Atlas PB | 7.63 | 7.48 | -1.9% | 786 |
| Age ≥ 75 | SQL Server | 5.58 | 5.58 | -0.0% | 586 |
| Age ≥ 75 | SQL Server Dapper | 3.87 | 3.87 | +0.0% | 406 |
| Age ≥ 75 | SQLite | 3.39 | 3.39 | -0.0% | 356 |
| Age ≥ 75 | SQLite Dapper | 3.85 | 3.85 | +0.0% | 404 |
| Student and age ≥ 40 | SegmentCore MP | 31.20 | 29.17 | -6.5% | 897 |
| Student and age ≥ 40 | SegmentCore PB | 27.68 | 25.66 | -7.3% | 789 |
| Student and age ≥ 40 | Atlas MP | 31.46 | 29.44 | -6.4% | 905 |
| Student and age ≥ 40 | Atlas PB | 27.94 | 25.93 | -7.2% | 797 |
| Student and age ≥ 40 | SQL Server | 18.67 | 18.67 | -0.0% | 574 |
| Student and age ≥ 40 | SQL Server Dapper | 12.82 | 12.82 | +0.0% | 394 |
| Student and age ≥ 40 | SQLite | 11.20 | 11.20 | -0.0% | 344 |
| Student and age ≥ 40 | SQLite Dapper | 12.76 | 12.76 | -0.0% | 392 |

## Complete-object comparison with SQL

Candidate medians use SQL timings from the same processes. With the same SQL code, the 100k Dapper range moved from 13.18 to 17.97 ms across the two sets of processes. That variation is a reason to treat close finishes cautiously. At 10k, for example, the SegmentCore MessagePack combined median of 3.97 ms and Dapper's 4.04 ms are close.

| Series | Operation | Objects | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10k | Exact ID | 1 | 0.0080 | 0.0085 | 0.0081 | 0.0083 | 0.107 | 0.0952 | 0.0196 | 0.0222 |
| 10k | Age ≥ 75 | 948 | 1.05 | 1.06 | 1.11 | 1.09 | 1.70 | 1.39 | 1.14 | 1.41 |
| 10k | Student and age ≥ 40 | 3,251 | 3.97 | 3.86 | 3.19 | 3.23 | 4.36 | 4.04 | 4.06 | 4.90 |
| 10k | Prefix | 1,000 | 1.54 | 1.80 | 1.36 | 1.38 | 3.60 | 3.40 | 1.11 | 1.39 |
| 10k | Suffix | 20 | 0.193 | 0.204 | 0.185 | 0.193 | 16.13 | 16.15 | 1.03 | 1.03 |
| 10k | Substring | 39 | 0.133 | 0.150 | 0.137 | 0.153 | 24.17 | 24.16 | 0.923 | 0.925 |
| 50k | Exact ID | 1 | 0.0085 | 0.0084 | 0.0077 | 0.0084 | 0.104 | 0.0995 | 0.0200 | 0.0229 |
| 50k | Age ≥ 75 | 4,758 | 8.47 | 7.95 | 7.78 | 6.87 | 7.82 | 6.35 | 18.38 | 19.81 |
| 50k | Student and age ≥ 40 | 16,266 | 36.80 | 37.36 | 34.93 | 30.97 | 27.83 | 28.33 | 71.62 | 80.48 |
| 50k | Prefix | 1,000 | 2.24 | 2.48 | 2.43 | 2.51 | 12.87 | 12.61 | 1.10 | 1.38 |
| 50k | Suffix | 96 | 1.26 | 1.41 | 1.24 | 1.20 | 79.96 | 79.31 | 7.86 | 7.92 |
| 50k | Substring | 195 | 0.613 | 0.554 | 0.474 | 0.430 | 121.02 | 120.54 | 7.46 | 7.30 |
| 100k | Exact ID | 1 | 0.0119 | 0.0110 | 0.0099 | 0.0101 | 0.0993 | 0.0954 | 0.0204 | 0.0230 |
| 100k | Age ≥ 75 | 9,522 | 34.71 | 34.96 | 28.84 | 26.73 | 19.54 | 17.97 | 42.88 | 42.41 |
| 100k | Student and age ≥ 40 | 32,534 | 83.62 | 79.27 | 66.92 | 61.83 | 63.71 | 61.24 | 150.55 | 162.62 |
| 100k | Prefix | 1,000 | 4.06 | 3.94 | 3.51 | 4.26 | 25.09 | 25.28 | 1.09 | 1.39 |
| 100k | Suffix | 192 | 3.77 | 3.67 | 2.68 | 2.81 | 160.06 | 161.41 | 16.17 | 16.32 |
| 100k | Substring | 390 | 2.23 | 2.29 | 1.05 | 0.835 | 240.09 | 244.00 | 14.85 | 15.10 |

### Lower medians out of six searches

| Size | Engine | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: |
| 10k | SegmentCore MP | 6/6 | 6/6 | 5/6 | 5/6 |
| 10k | SegmentCore PB | 6/6 | 6/6 | 5/6 | 5/6 |
| 10k | Atlas MP | 6/6 | 6/6 | 5/6 | 6/6 |
| 10k | Atlas PB | 6/6 | 6/6 | 5/6 | 6/6 |
| 50k | SegmentCore MP | 4/6 | 4/6 | 5/6 | 5/6 |
| 50k | SegmentCore PB | 4/6 | 4/6 | 5/6 | 5/6 |
| 50k | Atlas MP | 5/6 | 4/6 | 5/6 | 5/6 |
| 50k | Atlas PB | 5/6 | 4/6 | 5/6 | 5/6 |
| 100k | SegmentCore MP | 4/6 | 4/6 | 5/6 | 5/6 |
| 100k | SegmentCore PB | 4/6 | 4/6 | 5/6 | 5/6 |
| 100k | Atlas MP | 4/6 | 4/6 | 5/6 | 5/6 |
| 100k | Atlas PB | 5/6 | 4/6 | 5/6 | 5/6 |

The summary includes the dedicated text indexes and narrow exact searches. A user who mostly runs wide ranges should compare those rows directly.

### How much of the SQL gap closed

At 100k the combined query returns 32,534 objects. In the previous study, SegmentCore Protobuf took 234.40 ms before the serializer and batch changes and 90.89 ms after. Running that same source again here gave 94.62 ms. The new index and read changes brought it to 79.27 ms. Atlas Protobuf measured 136.18, 73.81, 74.13 and 61.83 ms respectively. Within this study its gap to Dapper on that query narrowed from 12.20 ms to 0.59 ms. The age range still has a substantial gap.

| Query | Provider | Original | Serializer study | Fresh baseline | This study |
| --- | ---: | ---: | ---: | ---: | ---: |
| Age ≥ 75 | SegmentCore MP | 64.48 | 38.21 | 43.79 | 34.71 |
| Age ≥ 75 | SegmentCore PB | 105.43 | 34.84 | 37.64 | 34.96 |
| Age ≥ 75 | Atlas MP | 35.74 | 25.17 | 26.66 | 28.84 |
| Age ≥ 75 | Atlas PB | 65.02 | 25.15 | 29.88 | 26.73 |
| Age ≥ 75 | SQL Server | 19.93 | 20.25 | 19.50 | 19.54 |
| Age ≥ 75 | SQL Server Dapper | 15.75 | 13.20 | 13.18 | 17.97 |
| Student and age ≥ 40 | SegmentCore MP | 163.52 | 94.21 | 97.85 | 83.62 |
| Student and age ≥ 40 | SegmentCore PB | 234.40 | 90.89 | 94.62 | 79.27 |
| Student and age ≥ 40 | Atlas MP | 79.81 | 78.99 | 79.67 | 66.92 |
| Student and age ≥ 40 | Atlas PB | 136.18 | 73.81 | 74.13 | 61.83 |
| Student and age ≥ 40 | SQL Server | 59.81 | 60.06 | 59.10 | 63.71 |
| Student and age ≥ 40 | SQL Server Dapper | 59.03 | 59.08 | 61.92 | 61.24 |

The first two timing columns summarize the earlier serializer experiment from `216641e` to `69292eb`. The next two use a fresh build of `69292eb` and the current changes. Dataset, filter, result size, engine order and runtime agree at 100k. The earlier study extended its measurement executable during testing. Recompilation, runtime conditions and SQL timings also vary. Use the last pair to assess this round of changes. Subtracting gains across studies would overstate the precision of the comparison.

### Beyond the parallel text window

For 150k records the culture-sensitive prefix and suffix scans stay sequential, bounding temporary memory. These two query-only pairs also verify the larger result sets with a full reopen. They are separate from the 72 main comparisons.

| Series | Operation | Objects | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 150k | Exact ID | 1 | 0.0113 | 0.0120 | 0.0083 | 0.0091 | 0.105 | 0.117 | 0.0208 | 0.0225 |
| 150k | Age ≥ 75 | 14,283 | 59.54 | 50.80 | 47.43 | 37.87 | 30.44 | 29.82 | 66.65 | 73.54 |
| 150k | Student and age ≥ 40 | 48,809 | 120.98 | 117.25 | 96.98 | 88.04 | 93.52 | 89.58 | 234.95 | 256.23 |
| 150k | Prefix | 1,000 | 14.65 | 16.32 | 17.18 | 13.37 | 36.62 | 36.45 | 1.11 | 1.47 |
| 150k | Suffix | 288 | 10.31 | 10.79 | 9.61 | 8.27 | 240.30 | 240.51 | 24.45 | 24.72 |
| 150k | Substring | 584 | 3.40 | 3.17 | 1.66 | 1.43 | 364.69 | 359.95 | 22.61 | 22.72 |

| Series | Operation | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB |
| --- | ---: | ---: | ---: | ---: | ---: |
| 150k | Age ≥ 75 | 81.18 → 59.54 | 65.57 → 50.80 | 52.33 → 47.43 | 47.53 → 37.87 |
| 150k | Student and age ≥ 40 | 144.92 → 120.98 | 140.57 → 117.25 | 117.92 → 96.98 | 111.77 → 88.04 |
| 150k | Prefix | 15.43 → 14.65 | 16.76 → 16.32 | 16.94 → 17.18 | 15.00 → 13.37 |
| 150k | Suffix | 10.66 → 10.31 | 10.90 → 10.79 | 10.01 → 9.61 | 9.27 → 8.27 |

Both pairs improved the age range by 9–27% and the combined search by 16–21% across the four combinations, using the median of each build's p50s to calculate those percentages. At 48,809 results Atlas Protobuf and Dapper were close at 88.04 versus 89.58 ms. Dapper's p95 was lower at 102.57 versus 158.87 ms. Dapper's prefix query ranged from 3.53 to 36.53 ms across processes with the same SQL code. That spread is larger than the difference between systems, so the 150k prefix ranking is inconclusive.

## Retained objects and concurrent readers

At 10,000 records the harness kept the source instances alive, including weakly held ones. In a normal workload the garbage collector can reclaim weak entries. A strong hit still needs to return an isolated copy. The revised cost model anticipates that work and can intersect a second index before copying.

### StrongObject

| Series | Operation | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB |
| --- | ---: | ---: | ---: | ---: | ---: |
| cache | Known key | 0.0010 → 0.0009 | 0.0013 → 0.0013 | 0.0009 → 0.0009 | 0.0012 → 0.0012 |
| cache | Exact ID | 0.0049 → 0.0049 | 0.0051 → 0.0050 | 0.0047 → 0.0046 | 0.0052 → 0.0055 |
| cache | Age ≥ 75 | 0.629 → 0.562 | 0.617 → 0.572 | 0.641 → 0.567 | 0.646 → 0.569 |
| cache | Student and age ≥ 40 | 3.55 → 2.25 | 3.28 → 2.16 | 3.54 → 2.16 | 3.31 → 2.14 |
| cache | Prefix | 1.02 → 0.995 | 1.10 → 1.05 | 1.14 → 0.972 | 1.41 → 0.983 |
| cache | Suffix | 0.139 → 0.119 | 0.160 → 0.126 | 0.147 → 0.117 | 0.163 → 0.125 |
| cache | Substring | 0.0490 → 0.0494 | 0.0586 → 0.0590 | 0.0488 → 0.0481 | 0.0586 → 0.0584 |

### WeakObject

| Series | Operation | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB |
| --- | ---: | ---: | ---: | ---: | ---: |
| cache | Known key | 0.0009 → 0.0009 | 0.0012 → 0.0013 | 0.0009 → 0.0009 | 0.0013 → 0.0013 |
| cache | Exact ID | 0.0048 → 0.0048 | 0.0050 → 0.0052 | 0.0049 → 0.0048 | 0.0052 → 0.0051 |
| cache | Age ≥ 75 | 0.642 → 0.580 | 0.675 → 0.587 | 0.639 → 0.580 | 0.635 → 0.583 |
| cache | Student and age ≥ 40 | 3.25 → 2.27 | 3.31 → 2.28 | 3.12 → 2.23 | 3.11 → 2.24 |
| cache | Prefix | 1.12 → 1.02 | 1.23 → 1.24 | 1.14 → 1.01 | 1.20 → 1.13 |
| cache | Suffix | 0.157 → 0.115 | 0.152 → 0.143 | 0.138 → 0.119 | 0.162 → 0.137 |
| cache | Substring | 0.0491 → 0.0491 | 0.0603 → 0.0601 | 0.0495 → 0.0491 | 0.0605 → 0.0601 |

### Four concurrent readers

Each number is the elapsed time to schedule and finish **all four** complete searches. All four result sets are verified. This test uses one local process. It does not simulate four independent machines.

| Series | Operation | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB |
| --- | ---: | ---: | ---: | ---: | ---: |
| readers4 | Exact ID × 4 | 0.0497 → 0.0439 | 0.0439 → 0.0440 | 0.0409 → 0.0433 | 0.0469 → 0.0377 |
| readers4 | Age ≥ 75 × 4 | 2.40 → 1.69 | 1.81 → 1.80 | 2.10 → 2.23 | 1.89 → 1.74 |
| readers4 | Student and age ≥ 40 × 4 | 12.74 → 12.02 | 10.50 → 9.87 | 10.49 → 10.28 | 9.80 → 8.76 |
| readers4 | Prefix × 4 | 2.24 → 2.07 | 2.34 → 2.03 | 2.00 → 2.28 | 2.05 → 2.02 |
| readers4 | Suffix × 4 | 0.331 → 0.323 | 0.332 → 0.310 | 0.273 → 0.251 | 0.285 → 0.271 |
| readers4 | Substring × 4 | 0.323 → 0.339 | 0.301 → 0.315 | 0.244 → 0.240 | 0.262 → 0.259 |
| readers-large | Exact ID × 4 | 0.0485 → 0.0393 | 0.0450 → 0.0409 | 0.0464 → 0.0357 | 0.0490 → 0.0487 |
| readers-large | Age ≥ 75 × 4 | 37.66 → 29.67 | 32.97 → 23.46 | 32.67 → 31.72 | 29.76 → 26.33 |
| readers-large | Student and age ≥ 40 × 4 | 108.65 → 96.60 | 96.98 → 92.05 | 90.14 → 87.72 | 88.27 → 79.65 |
| readers-large | Prefix × 4 | 7.49 → 3.46 | 7.15 → 5.82 | 8.38 → 5.70 | 7.54 → 5.68 |
| readers-large | Suffix × 4 | 4.46 → 2.59 | 3.65 → 2.47 | 4.22 → 2.02 | 3.64 → 1.80 |
| readers-large | Substring × 4 | 1.82 → 0.986 | 1.70 → 0.820 | 1.15 → 1.17 | 0.877 → 0.830 |

With four readers at 50k, both process pairs took less time on the age range and combined query in every engine and format. Group medians fell by 3–29% for the range and 3–11% for the combined query. Concurrency adds memory pressure. For example, the four simultaneous suffix searches allocated 17.2% more on SegmentCore MessagePack, even though they finished 41.8% sooner.

### GC and cache sensitivity

Each timing shows **p50 / p95**. `100k` uses workstation garbage collection and includes mutations. `metadata-server` is query-only with metadata caching and four requested server GC heaps. `retained` and `hot` are 100k query-only runs with a warm strong cache, using workstation and server GC respectively. `server` exercises both cache modes in the same 50k process with four server GC heaps and includes ordinal string checks. SQL Server runs separately from the benchmark client. The peak working set covers the entire client process across all engines and caches in that case. It cannot be attributed to one provider.

| Series | Cache | Query | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server Dapper | Process peak MB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 100k | MetadataOnly | Age ≥ 75 | 34.71 / 51.73 | 34.96 / 52.69 | 28.84 / 41.81 | 26.73 / 38.65 | 17.97 / 30.65 | 975–1,071 |
| 100k | MetadataOnly | Student and age ≥ 40 | 83.62 / 137.69 | 79.27 / 128.91 | 66.92 / 117.98 | 61.83 / 113.03 | 61.24 / 68.55 | 975–1,071 |
| metadata-server | MetadataOnly | Age ≥ 75 | 25.91 / 30.89 | 24.94 / 68.79 | 19.21 / 101.51 | 17.11 / 17.70 | 12.90 / 13.90 | 2,884–2,965 |
| metadata-server | MetadataOnly | Student and age ≥ 40 | 57.03 / 268.84 | 59.63 / 158.54 | 43.26 / 44.41 | 40.59 / 217.86 | 38.79 / 41.32 | 2,884–2,965 |
| retained | StrongObject | Age ≥ 75 | 18.29 / 30.91 | 13.97 / 30.21 | 16.44 / 33.37 | 17.35 / 32.79 | 14.11 / 29.94 | 1,273–1,316 |
| retained | StrongObject | Student and age ≥ 40 | 52.53 / 92.46 | 50.54 / 93.61 | 53.90 / 98.74 | 50.52 / 95.31 | 58.59 / 69.60 | 1,273–1,316 |
| hot | StrongObject | Age ≥ 75 | 7.64 / 11.01 | 6.72 / 7.02 | 7.12 / 7.46 | 6.28 / 6.57 | 13.06 / 13.79 | 2,868–3,120 |
| hot | StrongObject | Student and age ≥ 40 | 26.81 / 273.85 | 23.80 / 318.47 | 25.27 / 92.06 | 25.02 / 95.87 | 40.07 / 230.97 | 2,868–3,120 |
| server | MetadataOnly | Age ≥ 75 | 8.37 / 9.13 | 7.49 / 7.80 | 7.36 / 7.84 | 6.60 / 6.85 | 6.54 / 6.91 | 2,410–2,621 |
| server | MetadataOnly | Student and age ≥ 40 | 23.97 / 26.32 | 22.96 / 29.29 | 19.61 / 25.86 | 18.66 / 20.83 | 19.85 / 21.74 | 2,410–2,621 |
| server | StrongObject | Age ≥ 75 | 2.98 / 3.20 | 2.97 / 4.05 | 3.06 / 3.26 | 2.91 / 3.08 | 6.54 / 6.91 | 2,410–2,621 |
| server | StrongObject | Student and age ≥ 40 | 12.29 / 13.06 | 11.64 / 14.62 | 12.24 / 15.44 | 11.29 / 13.80 | 19.85 / 21.74 | 2,410–2,621 |

With workstation GC at 100k, the cached combined query took 50.52–53.90 ms against 58.59 ms with Dapper. Its p95s were higher at 92–99 ms against 69.60 ms. The age range was more variable. SegmentCore MessagePack took 12.3% longer and Atlas Protobuf took 6.9% longer than their corresponding baselines by median time. Each won one pair and lost the other.

The measurements above use a retained-input workload for the object cache modes. In the `hot` runs both builds used server GC. The new code reduced the two-condition p50 by 32–40% against the corresponding baseline libraries. In the same runs, all four medians were below Dapper. Check the pause distribution before opting in.

### Longer repeat with cached objects

We ran the combined filter by itself with 100,000 records, StrongObject, four requested server GC heaps, and 120 measured calls per process in two pairs. The last two columns cover both candidate processes. Each query returns 32,534 objects and the code checks all six fields.

| Provider | Before | After | Change | Before p95 | After p95 | Max | Calls >100 ms / 240 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| SegmentCore MP | 43.92 | 26.47 | -39.7% | 60.10 | 35.86 | 321.88 | 6 |
| SegmentCore PB | 35.22 | 24.56 | -30.2% | 45.17 | 36.07 | 333.05 | 8 |
| Atlas MP | 39.16 | 24.94 | -36.3% | 56.34 | 37.19 | 295.89 | 7 |
| Atlas PB | 34.05 | 23.64 | -30.6% | 47.73 | 34.19 | 232.90 | 6 |
| SQL Server | 43.10 | 43.85 | +1.7% | 47.25 | 48.96 | 229.99 | 6 |
| SQL Server Dapper | 38.86 | 38.56 | -0.8% | 40.44 | 39.63 | 4,967.19 | 5 |
| SQLite | 140.28 | 138.57 | -1.2% | 147.26 | 145.78 | 381.32 | 240 |
| SQLite Dapper | 151.01 | 151.50 | +0.3% | 157.53 | 157.72 | 515.21 | 240 |

The improvement held in both process orders. InterfaceDB's combined medians were 31–39% below Dapper here and managed allocation fell by 35% against its own previous code. Each query still allocated 24.3–27.8 MB, against Dapper's 12.8 MB. Peak working set across all engines in each candidate process reached 3.58–3.81 GB. Those figures reflect substantially more calls than the shorter cache sweep. A strong cache keeps the live dataset in memory and increases the cost of collecting it.

All providers had long calls. The slowest Dapper sample was 4,967 ms, call 54 in the reverse-order process, compared with 215 ms in the other candidate process. It remains in the raw results and the table. We do not know what caused it. The other process on its own still favored all four InterfaceDB medians.

### What coincided with long calls

A separate candidate-only run measured changes in `GC.GetTotalPauseDuration()` around each call. It used the same product DLLs and full verification. The modified runner had no SQL connection. The `strong` and `metadata` series used 100k records and server GC. The `group` series timed four readers over 50k records with metadata caching and workstation GC. Each ran in both engine orders.

To count long calls, this diagnostic pools individual samples from the two processes. The limit is 100 ms for one query and 150 ms for a group of four. The pause column shows how much the process-wide GC pause counter advanced around the slowest call. The runtime can report a pause near the boundary of a call. These figures indicate overlap and cannot identify the cause of an individual outlier in a different run.

| Series | Provider | Calls | Pooled p50 | Pooled p95 | Slowest | Pause at slowest | Limit | Over limit | Of those with ≥50 ms pause |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| strong | SegmentCore MP | 240 | 25.48 | 36.01 | 521.23 | 495.03 | 100 | 6 | 6 |
| strong | SegmentCore PB | 240 | 24.39 | 30.94 | 296.12 | 271.93 | 100 | 6 | 6 |
| strong | Atlas MP | 240 | 25.31 | 38.87 | 283.61 | 257.77 | 100 | 6 | 6 |
| strong | Atlas PB | 240 | 23.99 | 30.14 | 187.60 | 157.49 | 100 | 4 | 4 |
| metadata | SegmentCore MP | 240 | 57.08 | 67.05 | 300.78 | 240.69 | 100 | 7 | 7 |
| metadata | SegmentCore PB | 240 | 56.46 | 65.39 | 336.33 | 277.62 | 100 | 8 | 8 |
| metadata | Atlas MP | 240 | 40.24 | 50.67 | 239.09 | 189.58 | 100 | 8 | 8 |
| metadata | Atlas PB | 240 | 37.50 | 43.15 | 214.37 | 174.13 | 100 | 6 | 6 |
| group | SegmentCore MP | 128 | 101.44 | 122.42 | 135.89 | 74.95 | 150 | 0 | 0 |
| group | SegmentCore PB | 128 | 96.63 | 115.15 | 125.97 | 60.95 | 150 | 0 | 0 |
| group | Atlas MP | 128 | 87.08 | 121.16 | 135.05 | 74.18 | 150 | 0 | 0 |
| group | Atlas PB | 128 | 84.76 | 107.97 | 114.02 | 67.11 | 150 | 0 | 0 |

Of 1,920 single-reader calls, 51 exceeded 100 ms. All 51 coincided with at least 50 ms of additional managed GC pause time. The longest retained-object call took about 521 ms, with roughly 495 ms of process-wide pauses. None of the 512 four-reader groups exceeded 150 ms in this diagnostic. The counters show overlap and do not isolate which allocation triggered a collection. Reducing temporary allocations while keeping independent copies is a better next experiment than changing a global GC default.

### Ordinal string operations

This 50k server GC run measures both one-argument and explicit ordinal string comparisons. Use this overload only if the application requires ordinal comparison. No culture-sensitive query is rewritten.

| Series | Operation | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB |
| --- | ---: | ---: | ---: | ---: | ---: |
| server | Prefix | 6.73 → 2.29 | 6.40 → 2.55 | 6.00 → 2.13 | 6.75 → 2.01 |
| server | Ordinal prefix | 1.03 → 0.972 | 1.00 → 0.944 | 1.09 → 1.08 | 1.12 → 1.14 |
| server | Suffix | 3.70 → 1.32 | 3.64 → 1.42 | 2.89 → 1.25 | 3.23 → 1.15 |
| server | Ordinal suffix | 0.436 → 0.441 | 0.380 → 0.387 | 0.346 → 0.354 | 0.325 → 0.328 |

## File, TCP and the two serializers

### File with 4,000 records

File shares index planning but has a different physical read path. Its metadata-only combined-query result varied by less than 3% in either format. Retaining objects removed about one-third of managed allocations for that query. The median dropped by 22% with MessagePack and 29% with Protobuf. The MessagePack p95 rose by about 4% in that case.

| Operation | MP before | MP after | MP p95 | PB before | PB after | PB p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Known key | 0.0697 | 0.0696 | 0.0801 | 0.0708 | 0.0721 | 0.0816 |
| Exact ID | 0.0944 | 0.0862 | 0.138 | 0.0909 | 0.0930 | 0.204 |
| Age ≥ 75 | 7.12 | 7.16 | 9.86 | 7.01 | 7.26 | 10.26 |
| Student and age ≥ 40 | 25.40 | 24.77 | 28.85 | 25.24 | 25.23 | 29.29 |
| Prefix | 19.66 | 19.51 | 22.20 | 20.23 | 19.72 | 22.75 |
| Suffix | 0.348 | 0.333 | 0.460 | 0.351 | 0.369 | 0.562 |
| Substring | 0.386 | 0.377 | 0.470 | 0.405 | 0.389 | 0.482 |
| Verify all records | 82.85 | 81.41 | 92.27 | 82.61 | 80.96 | 87.20 |
| Seed 200 records | 630.95 | 624.91 | 694.71 | 621.57 | 638.33 | 678.29 |
| Update | 5.34 | 5.46 | 5.86 | 5.40 | 5.52 | 5.87 |
| Delete | 1.79 | 1.87 | 2.16 | 1.78 | 1.89 | 2.25 |

The query-only repeat used retained StrongObject entries at the same size.

| Operation | MP before | MP after | MP p95 | PB before | PB after | PB p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Known key | 0.0011 | 0.0011 | 0.0016 | 0.0014 | 0.0014 | 0.0019 |
| Exact ID | 0.0048 | 0.0049 | 0.0102 | 0.0051 | 0.0051 | 0.0069 |
| Age ≥ 75 | 0.407 | 0.407 | 0.422 | 0.498 | 0.495 | 0.524 |
| Student and age ≥ 40 | 1.99 | 1.55 | 3.20 | 2.44 | 1.73 | 2.72 |
| Prefix | 1.26 | 1.26 | 2.25 | 1.50 | 1.49 | 2.40 |
| Suffix | 0.0821 | 0.0645 | 0.0684 | 0.0824 | 0.0649 | 0.0699 |
| Substring | 0.0225 | 0.0227 | 0.0290 | 0.0264 | 0.0263 | 0.0302 |
| Verify all records | 5.67 | 5.36 | 13.24 | 6.35 | 6.13 | 13.55 |

### Typed TCP repository

These 512-record tests exercise loopback TLS with signed JWT authentication and subject isolation. They include repository/session work, full snapshot checks, a revision advance on each save and validation of unchanged and one-key deltas. Each format runs in its own process.

| Operation | MP before | MP after | MP p95 | PB before | PB after | PB p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact ID | 16.06 | 15.76 | 18.95 | 15.75 | 15.33 | 19.22 |
| Age ≥ 75 | 16.50 | 15.75 | 17.14 | 16.13 | 15.53 | 17.25 |
| No changes | 3.27 | 3.14 | 3.62 | 3.21 | 3.10 | 3.65 |
| Save existing | 18.33 | 17.64 | 21.16 | 17.50 | 17.70 | 21.50 |
| One changed key | 7.01 | 6.74 | 7.41 | 6.74 | 6.73 | 7.39 |

### Encoded store over a persistent connection

The following **microseconds** include all work in the operation. A page contains 128 objects. Both formats use the existing MessagePack command framing with a persistent mutual-TLS connection to a local SegmentCore store. The encoded payload varies. The local controls use the same store without TCP. This separate benchmark has 9,984 records.

| Operation | MP before | MP after | MP p95 | PB before | PB after | PB p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Encode 128 records | 50.05 | 48.70 | 52.40 | 87.65 | 87.50 | 93.80 |
| Decode 128 records | 66.55 | 65.85 | 72.60 | 94.20 | 93.85 | 97.95 |
| Local read · bytes | 3.70 | 3.75 | 4.45 | 3.75 | 3.60 | 4.30 |
| Local read · object | 4.35 | 4.40 | 5.00 | 4.60 | 4.60 | 5.15 |
| Local page · 128 objects | 1,664.80 | 1,675.10 | 2,952.15 | 1,697.35 | 1,310.45 | 2,910.15 |
| Local replace | 1,372.00 | 1,376.45 | 2,410.65 | 1,446.50 | 1,388.00 | 2,476.10 |
| TLS read · bytes | 57.35 | 59.05 | 89.25 | 57.55 | 57.30 | 77.70 |
| TLS read · object | 59.40 | 60.80 | 84.70 | 60.95 | 61.45 | 82.15 |
| TLS page · 128 objects | 575.30 | 593.10 | 683.80 | 566.60 | 568.20 | 641.25 |
| TLS replace | 1,421.85 | 1,418.95 | 1,924.20 | 1,467.40 | 1,426.05 | 2,065.55 |

The persistent connection returned a single object in about 61 microseconds with either format. MessagePack pages took 3.1% longer than the baseline. The two typed TCP searches were about 2–5% faster but still took over 15 ms at 512 records. They include session setup and transfer work. These local figures do not establish a throughput improvement over a production network.

### Isolated codec cost

Microseconds **per record** from batches of 128. Short records use the normal synthetic content. The larger fixture uses 4,096 ASCII content bytes. Each format produced identical length-prefixed envelope digests on both builds.

| Payload | Format | Bytes per envelope | Encode µs | Decode µs | Revision µs | Before decode µs |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| small | MessagePack | 270.51 | 0.391 | 0.525 | 0.0223 | 0.518 |
| small | Protobuf | 153.52 | 0.671 | 0.726 | 0.300 | 0.724 |
| 4k | MessagePack | 4,331.64 | 1.08 | 1.15 | 0.0242 | 1.16 |
| 4k | Protobuf | 4,215.77 | 1.73 | 1.50 | 0.307 | 1.39 |

MessagePack remained faster at encoding and decoding both test objects. The short Protobuf envelope used about 43% fewer bytes. Protobuf also used about 14% less total file space on both log engines after the 100k workload. The 4 KiB Protobuf decode median was 7.8% higher than in the baseline runs. The codecs use the same source as the baseline. This study does not support a global switch of format. Converting an existing store requires explicit compatibility planning, including the handling of local versus UTC timestamps.

### Footprint after mutations

These are median logical file lengths for the tested stores, including their local index and log files. SQL Server database file lengths were unavailable. Retention and maintenance can change these sizes.

| Series | Provider | Rows left | MessagePack MB | Protobuf MB | Size change |
| --- | ---: | ---: | ---: | ---: | ---: |
| 10k | SegmentCore | 9,800 | 11.04 | 8.84 | -19.9% |
| 10k | Atlas | 9,800 | 7.86 | 6.76 | -14.0% |
| 50k | SegmentCore | 49,800 | 37.82 | 32.40 | -14.3% |
| 50k | Atlas | 49,800 | 39.12 | 33.70 | -13.9% |
| 100k | SegmentCore | 99,800 | 80.40 | 69.58 | -13.5% |
| 100k | Atlas | 99,800 | 78.20 | 67.38 | -13.8% |
| file | File | 3,880 | 1.05 | 0.623 | -40.7% |

## Durability, writes and reopening

The **single-insert** case below uses one key prefix, 2,000 records and ExplicitFlush on both log engines. Each sample is one independent save. These medians changed by less than 1% from baseline for all four InterfaceDB combinations. SQLite used WAL with synchronous FULL. SQL Server had delayed durability disabled. The test compares these configured systems on one drive. It does not establish equivalence under physical power loss.

| Series | Operation | Objects | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| inserts | Insert one | 1 | 3.16 | 3.10 | 3.04 | 3.07 | 0.226 | 0.239 | 3.15 | 3.16 |
| inserts | Update | 1 | 3.17 | 3.12 | 3.13 | 3.08 | 0.218 | 0.239 | 3.19 | 3.22 |
| inserts | Delete | 1 | 3.16 | 3.12 | 3.12 | 3.08 | 0.215 | 0.224 | 3.17 | 3.24 |

The main workloads use eight key prefixes, a mutation WAL and WriteThrough for both log engines. InterfaceDB uses SaveMany for batches, SQLite uses a transaction, and SQL Server uses one parameterized multi-row INSERT. SQL Server bulk copy is outside this comparison. Updates and deletes in InterfaceDB also load the record and check its revision. SQL uses a key-based statement. The known-key read starts from the resolved physical key for InterfaceDB and issues an exact query for SQL. Existence checks only confirm a key. Reopen and full verification perform different work in the adapters. Reopen has one observation in each process.

| Series | Operation | Objects | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10k | Known key | 1 | 0.0035 | 0.0039 | 0.0032 | 0.0036 | 0.113 | 0.0953 | 0.0194 | 0.0221 |
| 10k | Key exists | 1 | 0.0002 | 0.0002 | 0.0002 | 0.0001 | 0.105 | 0.104 | 0.0178 | 0.0186 |
| 10k | Reopen | 10,000 | 509.58 | 309.00 | 308.08 | 219.69 | 6.67 | 2.92 | 11.13 | 12.89 |
| 10k | Verify all records | 10,000 | 19.49 | 15.70 | 17.33 | 16.98 | 15.99 | 9.84 | 10.01 | 14.86 |
| 10k | Seed 200 records | 200 | 4.28 | 4.04 | 3.52 | 2.36 | 21.53 | 41.06 | 5.19 | 5.29 |
| 10k | Update | 1 | 0.220 | 0.210 | 0.206 | 0.189 | 0.208 | 0.209 | 3.21 | 3.21 |
| 10k | Delete | 1 | 0.192 | 0.196 | 0.195 | 0.178 | 0.215 | 0.216 | 3.18 | 3.18 |
| 50k | Known key | 1 | 0.0035 | 0.0039 | 0.0033 | 0.0036 | 0.0984 | 0.0930 | 0.0201 | 0.0226 |
| 50k | Key exists | 1 | 0.0002 | 0.0002 | 0.0003 | 0.0001 | 0.0985 | 0.0961 | 0.0179 | 0.0191 |
| 50k | Reopen | 50,000 | 1,645.08 | 992.63 | 996.26 | 906.96 | 7.03 | 3.07 | 16.64 | 14.95 |
| 50k | Verify all records | 50,000 | 100.92 | 96.49 | 109.33 | 101.66 | 89.37 | 83.39 | 70.83 | 93.25 |
| 50k | Seed 200 records | 200 | 5.24 | 2.35 | 2.45 | 2.16 | 21.36 | 41.09 | 6.18 | 6.53 |
| 50k | Update | 1 | 0.204 | 0.209 | 0.201 | 0.199 | 0.224 | 0.219 | 3.23 | 3.21 |
| 50k | Delete | 1 | 0.188 | 0.187 | 0.191 | 0.194 | 0.199 | 0.206 | 3.18 | 3.18 |
| 100k | Known key | 1 | 0.0053 | 0.0057 | 0.0033 | 0.0036 | 0.100 | 0.0904 | 0.0198 | 0.0225 |
| 100k | Key exists | 1 | 0.0002 | 0.0002 | 0.0003 | 0.0001 | 0.0954 | 0.0994 | 0.0173 | 0.0187 |
| 100k | Reopen | 100,000 | 2,751.67 | 2,016.12 | 1,848.20 | 1,820.11 | 7.36 | 3.74 | 19.19 | 16.08 |
| 100k | Verify all records | 100,000 | 258.87 | 253.97 | 226.93 | 220.53 | 185.69 | 173.02 | 157.16 | 192.11 |
| 100k | Seed 200 records | 200 | 4.50 | 2.34 | 2.30 | 2.29 | 21.31 | 41.56 | 6.84 | 7.23 |
| 100k | Update | 1 | 0.209 | 0.222 | 0.195 | 0.196 | 0.230 | 0.220 | 3.24 | 3.17 |
| 100k | Delete | 1 | 0.212 | 0.201 | 0.197 | 0.191 | 0.206 | 0.207 | 3.20 | 3.14 |

### Before and after on the log stores

| Series | Operation | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB |
| --- | ---: | ---: | ---: | ---: | ---: |
| 10k | Known key | 0.0035 → 0.0035 | 0.0038 → 0.0039 | 0.0032 → 0.0032 | 0.0036 → 0.0036 |
| 10k | Key exists | 0.0002 → 0.0002 | 0.0002 → 0.0002 | 0.0002 → 0.0002 | 0.0001 → 0.0001 |
| 10k | Reopen | 493.83 → 509.58 | 319.39 → 309.00 | 328.86 → 308.08 | 248.17 → 219.69 |
| 10k | Verify all records | 18.23 → 19.49 | 16.18 → 15.70 | 17.62 → 17.33 | 16.09 → 16.98 |
| 10k | Seed 200 records | 4.44 → 4.28 | 4.12 → 4.04 | 3.51 → 3.52 | 2.31 → 2.36 |
| 10k | Update | 0.226 → 0.220 | 0.219 → 0.210 | 0.205 → 0.206 | 0.201 → 0.189 |
| 10k | Delete | 0.209 → 0.192 | 0.193 → 0.196 | 0.196 → 0.195 | 0.189 → 0.178 |
| 50k | Known key | 0.0036 → 0.0035 | 0.0038 → 0.0039 | 0.0032 → 0.0033 | 0.0036 → 0.0036 |
| 50k | Key exists | 0.0002 → 0.0002 | 0.0002 → 0.0002 | 0.0003 → 0.0003 | 0.0001 → 0.0001 |
| 50k | Reopen | 1,642.23 → 1,645.08 | 915.65 → 992.63 | 949.45 → 996.26 | 910.53 → 906.96 |
| 50k | Verify all records | 97.79 → 100.92 | 93.93 → 96.49 | 107.37 → 109.33 | 98.31 → 101.66 |
| 50k | Seed 200 records | 5.30 → 5.24 | 2.51 → 2.35 | 2.37 → 2.45 | 2.23 → 2.16 |
| 50k | Update | 0.211 → 0.204 | 0.210 → 0.209 | 0.209 → 0.201 | 0.202 → 0.199 |
| 50k | Delete | 0.194 → 0.188 | 0.185 → 0.187 | 0.195 → 0.191 | 0.203 → 0.194 |
| 100k | Known key | 0.0054 → 0.0053 | 0.0057 → 0.0057 | 0.0033 → 0.0033 | 0.0036 → 0.0036 |
| 100k | Key exists | 0.0002 → 0.0002 | 0.0002 → 0.0002 | 0.0003 → 0.0003 | 0.0001 → 0.0001 |
| 100k | Reopen | 2,811.83 → 2,751.67 | 1,916.78 → 2,016.12 | 1,845.77 → 1,848.20 | 1,736.55 → 1,820.11 |
| 100k | Verify all records | 257.33 → 258.87 | 257.76 → 253.97 | 234.24 → 226.93 | 219.59 → 220.53 |
| 100k | Seed 200 records | 4.47 → 4.50 | 2.29 → 2.34 | 2.28 → 2.30 | 2.13 → 2.29 |
| 100k | Update | 0.204 → 0.209 | 0.215 → 0.222 | 0.193 → 0.195 | 0.194 → 0.196 |
| 100k | Delete | 0.214 → 0.212 | 0.196 → 0.201 | 0.186 → 0.197 | 0.186 → 0.191 |

### Checking the slower seed and reopen results

At 100k, 200-record Atlas Protobuf seed batches took 7.3% longer and SegmentCore Protobuf reopen took 5.2% longer, with both higher in all three original pairs. Startup and seeding can both be sensitive to which provider runs first. For example, in the main run the SegmentCore MessagePack seed median ranged from 2.28 ms with reversed order to 4.68 ms in the first position.

For a fresh check we isolated the two Protobuf stores in six more process pairs, alternating which store and which library build ran first. Each store had 500 batches and one timed reopen per process. We validated every row before and after reopen. This check keeps the same storage settings but leaves out SQL, MessagePack and the subsequent mutations.

| Engine | Operation | Before | After | Change | Median paired change | Faster pairs | Paired span |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| SegmentCore PB | Seed 200 records | 3.58 | 3.63 | +1.4% | +2.6% | 2/6 | -6.2% to +7.8% |
| Atlas PB | Seed 200 records | 3.55 | 3.66 | +3.2% | +3.5% | 1/6 | -3.5% to +6.8% |
| SegmentCore PB | Reopen | 2,575.01 | 2,527.77 | -1.8% | -1.6% | 6/6 | -4.9% to -0.5% |
| Atlas PB | Reopen | 2,263.33 | 2,258.61 | -0.2% | +0.5% | 3/6 | -7.4% to +4.2% |

SegmentCore's apparent reopen slowdown disappeared. All six repeat pairs were quicker, with a 1.8% lower median. Atlas reopen was mixed. Seeding remained a small concern. Atlas Protobuf batches were slower in five of the six pairs, by 3.2% overall. SegmentCore Protobuf batches were 1.4% slower overall. The repeat did not establish the cause. This is a read optimization and these data give no basis to claim better write speed.

## Why the results changed

- **Text scans.** For eligible one-argument prefix and suffix predicates, the index takes a snapshot of immutable value references before splitting work across at most eight workers. The caller's culture and the original key order are preserved. Only 16,384 to 131,072 indexed records qualify. Configured read concurrency, processor count and low-memory mode constrain the work. Each concurrent scan may rent up to 2 MiB of references on a 64-bit runtime. Other sizes use the sequential path.
- **Intersections.** An exact or sorted range leaf can filter a candidate set that belongs to the query. When a range matches more than half the store, the engine can remove nonmatching keys if the index covers every record. Missing and null values prevent that shortcut. A smaller second set or unsupported strategy keeps the separate-set algorithm. No index bucket is mutated.
- **Cached reads.** The planner values an avoided load at 12 for an isolated StrongObject copy and 2 for a shared StrongObject reference. The old mutable-cache recheck remains for shared references. File, SegmentCore and Atlas still isolate unsaved edits. SegmentCore and Atlas can probe the built-in cache in parallel for eligible windows with at least 512 distinct keys, pin weak hits during the copy and clear the borrowed reference arrays. Duplicate keys and custom caches stay on the conservative path.
- **SegmentCore on Windows.** Overlapping synchronous bulk groups of at least 32 records can use separate handles to the same segment. They share the existing maximum handle count with single-key and asynchronous reads. The trade-off is more handles in use within the limit, which can evict idle handles sooner. No new background threads or permanent cache of record data were introduced.

### Independent index probe

At 100k, this separate test compares candidate-key computation only. It checks the key set against the compiled predicate and compares a digest over the exact iteration order across both builds and both run orders. `both` and `inverted` put the role and age comparisons in opposite orders.

| Predicate | Keys | Before | After | Change | Before bytes | After bytes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| both | 32,534 | 8.10 | 1.93 | -76.1% | 3,020,778 | 1,511,178 |
| inverted | 32,534 | 7.74 | 1.76 | -77.3% | 3,020,776 | 1,511,161 |
| narrow | 4,761 | 0.995 | 0.843 | -15.3% | 1,712,690 | 203,896 |
| bounded | 34,123 | 8.17 | 1.42 | -82.6% | 3,021,084 | 1,511,362 |
| range | 9,522 | 0.295 | 0.315 | +6.7% | 202,809 | 202,834 |
| prefix | 1,000 | 9.03 | 2.46 | -72.8% | 73,152 | 26,040 |
| suffix | 192 | 4.94 | 1.74 | -64.8% | 7,376 | 7,936 |

### Where time remains

Separate instrumented MessagePack trials at 100k recorded 39 calls per shape. The table shows independent phase medians. They cannot be added to recover total wall time. The later trial includes the new batch and index paths before final cleanup. The formal results above have no phase instrumentation.

| Build | Engine | Search | Select | Prepare | Locate | Read frames | Decode and attach | Checksum |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Initial | SegmentCore | range | 1.12 | 5.04 | 9.07 | 19.65 | 2.46 | 2.89 |
| Initial | SegmentCore | prefix | 9.62 | 0.382 | 0.429 | 0.239 | 0.250 | 0.197 |
| Initial | SegmentCore | broadconjunction | 10.27 | 13.51 | 16.33 | 27.64 | 22.04 | 6.60 |
| Initial | Atlas | range | 1.00 | 4.80 | 3.15 | 8.35 | 6.72 | 2.02 |
| Initial | Atlas | prefix | 9.12 | 0.305 | 0.254 | 0.151 | 0.213 | 0.181 |
| Initial | Atlas | broadconjunction | 9.44 | 11.56 | 5.04 | 19.54 | 21.18 | 6.91 |
| Trial | SegmentCore | range | 1.04 | 1.66 | 8.62 | 10.80 | 5.74 | 2.76 |
| Trial | SegmentCore | prefix | 3.16 | 0.147 | 0.441 | 0.205 | 0.229 | 0.192 |
| Trial | SegmentCore | broadconjunction | 3.54 | 5.09 | 15.72 | 28.90 | 23.90 | 6.54 |
| Trial | Atlas | range | 0.901 | 1.66 | 3.69 | 11.35 | 5.95 | 1.98 |
| Trial | Atlas | prefix | 2.75 | 0.118 | 0.277 | 0.124 | 0.196 | 0.176 |
| Trial | Atlas | broadconjunction | 3.26 | 4.71 | 6.09 | 20.30 | 20.35 | 6.81 |

SegmentCore's checkpoint resolution and record reads still cost time, and both engines must validate frames, deserialize records and attach envelopes. The 100k combined-filter case in the initial I/O probe asked for 129.87 MB of SegmentCore MessagePack data for 11.71 MB of selected frames. The narrower 2 KiB gap trial asked for 15.22 MB but required 28,840 reads instead of 1,581. Some 50k ranges became over 20% slower. These are requested bytes from batched reads, excluding the first scalar lookup, checkpoint I/O and the OS file cache.

### Experiments left out

- A larger 4,096-key window, more slots per worker, changing the checkpoint read width and a fixed 2 KiB sparse gap gave mixed results. The current read windows and default gap settings stay in place.
- Reusing caller-owned slots and adding a typed MessagePack reader delegate failed to show reliable gains across the short and large fixtures. The typed reader was slower on the larger payload.
- Changing public record classes to structs would change the API and gave little allocation reduction. Returning cached references directly would expose uncommitted edits. Neither change was adopted.
- We kept the existing durability settings, culture behavior, predicate validation and per-record identity checks. No library GC setting changed.

### Where to focus next

1. **Broad reads with a metadata cache.** Measure the cost of a lookup, a frame read and a decoded record separately at 100k. Measure whether the current grouping of nearby checkpoint entries can avoid repeated work without increasing the number of physical reads. Confirm the effect on both sparse and dense ranges. Retain frame validation and the caller's result order.
2. **Allocation under load.** Compare the allocation cost of temporary arrays and envelope construction in the 240-call test. Test any reduction with collected weak entries, concurrent readers and retained editable copies. Reuse only private temporary storage that can be cleared before returning it.
3. **Writes.** Isolate the Protobuf batch result with multiple engine orders and per-flush timings. Keep the same durability and conflict checks. A faster flush policy is a separate operating choice.

## Method and verification

The campaign ran on an AMD Ryzen 9 3950X with 32 logical processors, Windows 10 build 19045, SDK 10.0.403, .NET 10.0.14, SQLite 3.53.4 and local SQL Server Developer 16.0.1000.6. The 112 successful benchmark processes in the original paired comparison contain 1,251,720 timed samples, including seed, lookup and existence checks. The 83 follow-up processes contribute another 500,104 samples, bringing the total to 195 processes and 1,751,824 samples. These totals include seeds and startup calls and exclude exploratory work, diagnostics and historical data. The SQL fixture disables notifications, watchers, background maintenance and telemetry for the repository workload. SegmentCore uses four stripes. Its primary-index mode is Automatic except in the explicit Resident experiment. The OS cache stays warm. No competing test or build was scheduled during the measurements.

**Verification before the cache fix** ran 1,835 passing tests with 13 skipped and 0 failures in 11 projects, plus 50 separate integration checks. The materialization self-test, planner validation and quick SegmentCore pilot with 2,100 records and backup restore passed. Twelve provider, serializer and encryption combinations were checked over 48 cross-build phases with 16 additional timestamp observations. A differential index probe covered six cultures, six size boundaries, nullable fields, 12,000 mixed updates and removals, and overlapping reads and writes. Additional checks against the old binaries and single-processor runs are separate from the suite counts.

**Verification on the final code** covered all 11 Windows test projects with 1,838 passes, 13 skips and zero failures. The skips concern Unix permissions, symbolic links and case-sensitive paths. The separate 50 integration checks, planner validation, three materialization checks, backup and restore pilot, 48 compatibility phases and 16 timestamp observations passed again. Another 45 targeted cases passed with one logical processor. The focused Linux run passed 143 cases on Ubuntu 24.04 under WSL2 with a Windows-mounted volume. These checks overlap and are kept separate. The Linux run did not include every test project or a new SQL timing study.

The public-source boundary check covered 44 projects. This development run excluded Docker and live Keycloak integration. Existing Release warnings include NU1903 on Microsoft.Bcl.Cryptography 10.0.2 and two uses of an obsolete generator in test code. Update the affected dependency and repeat release checks before publishing. See the [Microsoft advisory](https://github.com/advisories/GHSA-jhxf-6qff-p2jg). Dependencies were kept constant for these experiments.

For repeat runs use `StorageBenchmarks.Transactions` with `--sql-comparison --compare-serializers --skip-file --include-atlas` and the guide in `StorageBenchmarks.Transactions/ProductionGate/SQL_COMPARISON.md`. The following example runs one of the main cases. Repeat with the same executable and alternate the product DLLs. Use the same SQL Server database configuration, reverse the second pair with `--reverse` and keep results from every pair. Use a dedicated test database and temporary directory.

```powershell
dotnet run -c Release --project StorageBenchmarks.Transactions -- --sql-comparison --compare-serializers --skip-file --include-atlas --cache=MetadataOnly --records=100000 --seed-batch=200 --key-prefixes=8 --iterations=15 --warmup-ms=3000 --segment-durability=WriteThrough --include-sqlserver --include-sqlserver-dapper --measure-snapshot --read-probes --mutation-limit=200 --output=100k-1.json
```

The results describe this development machine and workload. They do not qualify Android, iOS, cold disks, wide-area TCP, untested hardware or physical power loss.
