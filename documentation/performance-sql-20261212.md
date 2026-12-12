# InterfaceDB performance against SQL Server and SQLite

12 December 2026 · Windows · .NET 10 Release · development build after preview.18

## Decision

**Keep the read improvements.** In the 10,000-record comparison, SegmentCore had a lower median time than local SQL Server for all six standard searches in each of three runs. Atlas led SQL Server on four of the six by median. Both beat direct SQLite on three. The suffix and substring wins depend on the indexes configured here. The count excludes separate ordinal, snapshot and membership probes. No single engine won across all operations.

- **For the range returning 948 objects**, SegmentCore went from 4.28 to 1.35 ms and Atlas from 5.80 to 1.81 ms. SQL Server took 1.67 ms and direct SQLite 1.20 ms. SegmentCore took 19% less time than SQL Server at the median. Their p95 times were effectively even.
- **For 3,251 matching objects**, SegmentCore went from 12.50 to 4.40 ms and Atlas from 11.72 to 5.23 ms. SQL Server took 4.82 ms and direct SQLite 4.19 ms. SegmentCore's median lead over SQL Server was small, and SQL Server had the better p95.
- **For a single durable insert**, SQL Server took 0.230 ms and both InterfaceDB log engines were around 3.1 ms with ExplicitFlush. The existing WriteThrough option measured 0.169 ms for SegmentCore and 0.173 ms for Atlas in separate runs. No product durability default changed.
- **For TCP**, the largest gain was eliminating a full key inventory on an existing-key update. In the 100,000-row policy test it went from 16.21 to 1.93 ms. An ordinary typed TCP search still has substantial session and snapshot costs.
- **At 50,000 records**, SQL Server took 7.825 ms for the 4,758-row range, ahead of SegmentCore at 13.60 ms and Atlas at 12.85 ms. See the larger dataset below for the different layout and all results.

### How many of the six searches beat each control?

Each count uses lower median latency for the same query, dataset and build group. It gives equal weight to each query and says nothing about how often an application runs it. The 50,000-row experiment also changes key layout and seeding. Compare before and after within a row.

| Records | Engine | SQL Server | SQLite | SQLite with Dapper |
| --- | --- | ---: | ---: | ---: |
| 10,000 | SegmentCore | 2 → 6 | 2 → 3 | 2 → 5 |
| 10,000 | Atlas | 2 → 4 | 2 → 3 | 2 → 3 |
| 10,000 | File | 2 → 3 | 1 → 2 | 1 → 2 |
| 50,000 | SegmentCore | 2 → 4 | 2 → 5 | 2 → 5 |
| 50,000 | Atlas | 2 → 4 | 3 → 5 | 3 → 5 |

The common 10,000-row wins over SQL Server before the changes were exact ID and substring. SegmentCore added range, role and age, prefix and suffix. Atlas added prefix and suffix. File added suffix. The two extra index modes matter for comparisons of suffix and substring.

## Main comparison

All times below are **milliseconds per completed operation**, unless labeled otherwise. Lower is better. Each cell in this section is the median of three process-level measurements. “SQLite” means Microsoft.Data.Sqlite directly. “Dapper” means Dapper over that same SQLite engine. Each SQL control is taken from the optimized group, alongside the InterfaceDB measurements.

### Median latency after the changes

| Operation | Rows | SegmentCore | Atlas | File | SQL Server | SQLite | Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact ID | 1 | 0.0080 | 0.0081 | 0.0850 | 0.110 | 0.0194 | 0.0219 |
| Age ≥ 75 | 948 | 1.352 | 1.812 | 18.17 | 1.674 | 1.202 | 1.474 |
| Role and age | 3,251 | 4.402 | 5.230 | 66.46 | 4.820 | 4.188 | 5.163 |
| Prefix | 1,000 | 1.693 | 1.782 | 20.70 | 3.694 | 1.163 | 1.467 |
| Suffix | 20 | 0.233 | 0.249 | 0.681 | 16.43 | 1.029 | 1.020 |
| Substring | 39 | 0.124 | 0.201 | 0.834 | 24.21 | 0.911 | 0.913 |
| Verify all | 10,000 | 21.15 | 19.61 | 210.36 | 16.06 | 10.91 | 14.65 |
| Known key | 1 | 0.0036 | 0.0035 | 0.0690 | 0.115 | 0.0194 | 0.0221 |
| Key exists | 1 | 0.0002 | 0.0003 | 0.0002 | 0.114 | 0.0174 | 0.0183 |
| Insert | 1 | 3.081 | 3.110 | 5.135 | 0.230 | 3.111 | 3.171 |
| Update | 1 | 3.150 | 3.182 | 5.288 | 0.231 | 3.196 | 3.187 |
| Delete | 1 | 3.061 | 3.168 | 1.746 | 0.207 | 3.096 | 3.126 |

The six searches return complete objects. The role and age predicate is `Role == "student" && Age >= 40`. The known-key probe resolves the physical identity before measurement and reads the full object. SQL performs its ordinary exact query. The existence probe tests membership only. The sub-microsecond InterfaceDB existence values are close to timer resolution. “Verify all” includes dictionary construction and checking all six fields on all 10,000 rows.

### Tail latency after the changes

Each cell is the median of the three within-process p95 values. A p95 indicates the time at or below which about 95% of the calls finished in that run. The snapshot series has only ten samples per run, so its nearest-rank p95 is the slowest sample.

| Operation | Rows | SegmentCore | Atlas | File | SQL Server | SQLite | Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact ID | 1 | 0.0089 | 0.0089 | 0.129 | 0.154 | 0.0222 | 0.0241 |
| Age ≥ 75 | 948 | 2.050 | 2.737 | 21.12 | 2.040 | 1.510 | 1.528 |
| Role and age | 3,251 | 5.839 | 6.745 | 73.49 | 5.588 | 4.767 | 5.806 |
| Prefix | 1,000 | 2.551 | 2.433 | 23.51 | 4.050 | 1.292 | 1.498 |
| Suffix | 20 | 0.371 | 0.349 | 0.907 | 17.32 | 1.056 | 1.036 |
| Substring | 39 | 0.172 | 0.256 | 1.010 | 24.68 | 0.941 | 0.943 |
| Verify all | 10,000 | 26.98 | 32.10 | 249.80 | 20.67 | 20.35 | 28.95 |
| Known key | 1 | 0.0044 | 0.0042 | 0.0749 | 0.149 | 0.0208 | 0.0242 |
| Key exists | 1 | 0.0002 | 0.0003 | 0.0003 | 0.160 | 0.0190 | 0.0198 |
| Insert | 1 | 3.222 | 3.299 | 5.615 | 0.324 | 3.310 | 3.348 |
| Update | 1 | 3.333 | 3.344 | 5.724 | 0.316 | 3.385 | 3.381 |
| Delete | 1 | 3.227 | 3.289 | 1.986 | 0.263 | 3.278 | 3.344 |

### Effect of the code changes

The starting point was the local working tree after the earlier December review fixes. The comparison therefore isolates this performance pass from that review. The final column shows the smallest and largest process medians observed after the changes. Percentages are changes in elapsed time relative to the starting build, calculated before rounding.

| Operation | Engine | Before | After | Time | After p95 | After p50 range |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Exact ID | SegmentCore | 0.0086 | 0.0080 | 7.0% less | 0.0089 | 0.0080–0.0082 |
| Exact ID | Atlas | 0.0088 | 0.0081 | 8.0% less | 0.0089 | 0.0079–0.0084 |
| Age ≥ 75 | SegmentCore | 4.281 | 1.352 | 68.4% less | 2.050 | 1.146–1.379 |
| Age ≥ 75 | Atlas | 5.801 | 1.812 | 68.8% less | 2.737 | 1.783–1.902 |
| Role and age | SegmentCore | 12.50 | 4.402 | 64.8% less | 5.839 | 4.310–4.490 |
| Role and age | Atlas | 11.72 | 5.230 | 55.4% less | 6.745 | 5.163–5.261 |
| Prefix | SegmentCore | 22.34 | 1.693 | 92.4% less | 2.551 | 1.533–1.836 |
| Prefix | Atlas | 22.68 | 1.782 | 92.1% less | 2.433 | 1.483–1.828 |
| Suffix | SegmentCore | 21.58 | 0.233 | 98.9% less | 0.371 | 0.225–0.260 |
| Suffix | Atlas | 21.47 | 0.249 | 98.8% less | 0.349 | 0.247–0.281 |
| Substring | SegmentCore | 0.236 | 0.124 | 47.4% less | 0.172 | 0.123–0.140 |
| Substring | Atlas | 0.636 | 0.201 | 68.4% less | 0.256 | 0.199–0.204 |
| Verify all | SegmentCore | 30.37 | 21.15 | 30.4% less | 26.98 | 20.65–21.62 |
| Verify all | Atlas | 32.28 | 19.61 | 39.2% less | 32.10 | 18.92–21.09 |
| Ordinal prefix | SegmentCore | 3.361 | 0.999 | 70.3% less | 1.836 | 0.974–1.149 |
| Ordinal prefix | Atlas | 2.856 | 1.039 | 63.6% less | 1.892 | 1.038–1.214 |
| Ordinal suffix | SegmentCore | 0.178 | 0.0783 | 56.0% less | 0.118 | 0.0775–0.106 |
| Ordinal suffix | Atlas | 0.364 | 0.127 | 65.2% less | 0.171 | 0.124–0.134 |

### File repository

Scanning text already held by the index avoided loading most files for the one-argument prefix and suffix searches. The standard suffix case went from about 211 ms to less than a millisecond. The benefit depends on enabling the suffix mode. The default string index covers exact and prefix only. Reads that genuinely require a large number of files still pay the per-file cost. File publication, sidecar locks and durable writes were retained.

| Operation | Engine | Before | After | Time | After p95 | After p50 range |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Exact ID | File | 0.0931 | 0.0850 | 8.7% less | 0.129 | 0.0847–0.0883 |
| Age ≥ 75 | File | 19.58 | 18.17 | 7.2% less | 21.12 | 18.07–18.45 |
| Role and age | File | 71.86 | 66.46 | 7.5% less | 73.49 | 65.46–66.56 |
| Prefix | File | 212.01 | 20.70 | 90.2% less | 23.51 | 20.20–21.21 |
| Suffix | File | 210.89 | 0.681 | 99.7% less | 0.907 | 0.643–0.779 |
| Substring | File | 0.884 | 0.834 | 5.6% less | 1.010 | 0.797–0.849 |
| Verify all | File | 223.17 | 210.36 | 5.7% less | 249.80 | 209.33–211.71 |
| Insert | File | 5.404 | 5.135 | 5.0% less | 5.615 | 5.088–5.139 |
| Update | File | 5.895 | 5.288 | 10.3% less | 5.724 | 5.230–5.415 |
| Delete | File | 2.155 | 1.746 | 19.0% less | 1.986 | 1.742–1.813 |

### What the text numbers mean

The one-argument `StartsWith` and `EndsWith` methods remain culture-sensitive. Eligible simple literal predicates now scan the **original indexed text** and only fetch candidate objects. This still examines all indexed values, holds the index read lock during that scan and re-evaluates the original predicate on candidates. Caller code runs outside the lock. Missing modes, unsupported shapes or providers without isolated reads retain their safe fallback. See [search index strategies](search-index-strategies.md).

Explicit `StringComparison.Ordinal` can instead use the radix lookup. On this ASCII fixture the ordinal prefix took 0.999 ms on SegmentCore and 1.039 ms on Atlas, against 1.163 ms for SQLite's indexed prefix. Select ordinal only where that meaning is correct. There was no automatic predicate rewrite.

The SQL schemas have primary-key, Age, Role + Age and Name indexes. They lack dedicated suffix and substring indexes. InterfaceDB has those extra indexes, including their write and memory costs. SQLite plans confirmed range and prefix index use and scans for suffix and substring. SQL Server used the benchmark's standard predicates. These results do not cover a tuned reversed column, full-text index or equivalent collation behavior on arbitrary Unicode data.

## Durability and writes

Each insert series saves 10,000 separate records into an initially empty repository. The update and delete series each cover 1,000 distinct, evenly spaced records. InterfaceDB first finds the object and applies its revision rules. SQL updates or deletes directly by primary key without emulating an InterfaceDB revision. SQL Server delayed durability was disabled. SQLite used WAL and synchronous FULL. File used durable per-object publication.

| Operation | Engine | ExplicitFlush before → after | WriteThrough before → after | WriteThrough p95 | SQL Server | SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Insert | SegmentCore | 3.121 → 3.081 | 0.165 → 0.169 | 0.230 | 0.230 | 3.111 |
| Insert | Atlas | 3.151 → 3.110 | 0.179 → 0.173 | 0.227 | 0.230 | 3.111 |
| Update | SegmentCore | 3.178 → 3.150 | 0.197 → 0.179 | 0.223 | 0.231 | 3.196 |
| Update | Atlas | 3.247 → 3.182 | 0.181 → 0.181 | 0.223 | 0.231 | 3.196 |
| Delete | SegmentCore | 3.157 → 3.061 | 0.186 → 0.178 | 0.223 | 0.207 | 3.096 |
| Delete | Atlas | 3.174 → 3.168 | 0.189 → 0.187 | 0.235 | 0.207 | 3.096 |

The main comparison deliberately selects ExplicitFlush for both log engines. SQL Server uses its own log settings and an autocommit for each independent statement. Atlas has WriteThrough as its store option default. The second experiment reruns both engines under WriteThrough with the same frozen builds, alternating order. SQL Server and SQLite here are references from the main matrix. The roughly 94% drop in insert time between the two flush settings is mostly a configuration effect. The read changes do not explain that difference.

Each build ran four times under WriteThrough, twice in each direction. Insert times vary by order and the individual runs overlap. The matched explicit-flush inserts changed only about 1% for either engine. There is no persuasive general single-write improvement from this code. Neither setting was tested through physical power loss.

### Batches and four simultaneous writers

Each sample measures the **entire group**, including scheduling for the four independent writes. Four processes per build balance forward and reverse order. Each batch run used 30 groups of 100 timed inserts. Each writer run used 200 groups of four. Three extra warm-up groups remained in each dataset. Validation checked every field before and after reopen and a range checksum including those rows.

| 100 inserts | Before | After | After p95 | After rows/s | After p50 range |
| --- | ---: | ---: | ---: | ---: | ---: |
| SegmentCore | 4.760 | 4.954 | 10.03 | 17,551 | 4.082–5.299 |
| Atlas | 5.059 | 5.264 | 14.81 | 14,994 | 4.677–5.716 |
| File | 335.18 | 339.67 | 380.59 | 291 | 325.99–348.49 |
| SQL Server | 7.117 | 7.169 | 8.798 | 13,564 | 6.997–7.411 |
| SQLite | 4.369 | 4.551 | 5.449 | 21,790 | 4.202–4.649 |
| Dapper | 4.729 | 4.770 | 6.168 | 20,022 | 4.471–4.900 |

| 4 independent inserts | Before | After | After p95 | After rows/s | After p50 range |
| --- | ---: | ---: | ---: | ---: | ---: |
| SegmentCore | 5.023 | 5.026 | 8.420 | 777 | 4.959–5.155 |
| Atlas | 6.362 | 6.331 | 6.733 | 653 | 6.157–6.536 |
| File | 19.18 | 18.89 | 22.44 | 212 | 18.61–19.46 |
| SQL Server | 0.396 | 0.390 | 0.522 | 9,637 | 0.381–0.399 |
| SQLite | 13.05 | 12.88 | 14.00 | 306 | 12.55–13.19 |
| Dapper | 13.14 | 12.88 | 13.88 | 302 | 12.48–13.20 |

Where one batch fits the application, SegmentCore finished 100 inserts in 4.95 ms and Atlas in 5.26 ms, ahead of SQL Server's 7.17 ms parameterized multi-row command. Direct SQLite took 4.55 ms. Both log engines had worse p95 than either direct SQL control. File's batch uses its per-object protocol. The other adapters use the provider batch commit or one SQL transaction. Results exclude SQL bulk loading APIs.

SQL Server completed four independent inserts in 0.39 ms. SegmentCore took 5.03 ms and Atlas 6.33 ms, both ahead of direct SQLite at 12.88 ms. The changes barely moved these figures. Do not combine independent saves unless the application can accept the different failure and acknowledgement boundary. Rates use total timed rows divided by the sum of timed group durations, then the median rate across processes.

## Four simultaneous readers

Each timed group starts four tasks in one process and waits for all four queries to complete. The row count sums all four readers. These measurements include task scheduling and result verification. Both log engines use WriteThrough for setup. Each run contains 50 measured groups per query.

| Operation | Rows | SegmentCore | Atlas | SQL Server | SQLite | Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact ID | 4 | 0.0437 | 0.0423 | 0.198 | 0.144 | 0.128 |
| Age ≥ 75 | 3,792 | 2.436 | 4.315 | 1.841 | 2.855 | 3.043 |
| Role and age | 13,004 | 12.60 | 14.54 | 6.832 | 20.28 | 20.85 |
| Prefix | 4,000 | 2.842 | 2.742 | 3.989 | 2.205 | 1.937 |
| Suffix | 80 | 0.364 | 0.730 | 16.63 | 4.469 | 4.442 |
| Substring | 156 | 0.307 | 1.031 | 24.88 | 4.085 | 4.044 |

| Operation | Engine | Before | After | Time | After p95 | After p50 range |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Exact ID | SegmentCore | 0.0430 | 0.0437 | 1.6% more | 0.0730 | 0.0370–0.0505 |
| Exact ID | Atlas | 0.0433 | 0.0423 | 2.4% less | 0.0630 | 0.0369–0.0476 |
| Age ≥ 75 | SegmentCore | 6.275 | 2.436 | 61.2% less | 4.903 | 2.406–2.466 |
| Age ≥ 75 | Atlas | 8.539 | 4.315 | 49.5% less | 5.437 | 4.284–4.345 |
| Role and age | SegmentCore | 30.31 | 12.60 | 58.4% less | 22.80 | 12.01–13.19 |
| Role and age | Atlas | 25.01 | 14.54 | 41.8% less | 22.51 | 14.31–14.77 |
| Prefix | SegmentCore | 44.26 | 2.842 | 93.6% less | 4.594 | 2.659–3.024 |
| Prefix | Atlas | 43.03 | 2.742 | 93.6% less | 4.564 | 2.498–2.987 |
| Suffix | SegmentCore | 40.19 | 0.364 | 99.1% less | 0.726 | 0.361–0.366 |
| Suffix | Atlas | 40.05 | 0.730 | 98.2% less | 0.899 | 0.709–0.751 |
| Substring | SegmentCore | 0.381 | 0.307 | 19.3% less | 0.419 | 0.304–0.311 |
| Substring | Atlas | 0.842 | 1.031 | 22.5% more | 1.200 | 1.014–1.049 |

The four-reader experiment uses 2 processes per build. For the broad conjunction, SQL Server finished in 6.832 ms. SegmentCore and Atlas needed 12.60 and 14.54 ms. Four simultaneous Atlas substring searches took 0.842 → 1.031 ms. The group slowed by 22% and both repeats showed the same direction, even as the single-reader version improved. The direct SQLite conjunction varied from 10.27 to 21.53 ms on the first pair with no SQL code change. Treat the two-process estimates as exploratory. Both concurrency tests run in a single client process. Multiple remote devices and independent processes modifying the same files remain untested.

## Key layout and larger datasets

### The same 10,000 records with one or eight routing prefixes

Three paired runs per layout, seeded in groups of 200, with 55 timed reads per shape and a 3 s warm-up. The one-prefix control uses the standard IDs. The alternative cycles the first three characters through `p00` to `p07` without changing ID length or other fields. Both use WriteThrough. These are comparisons within this experiment.

| Operation | SegmentCore · 1 | SegmentCore · 8 | Atlas · 1 | Atlas · 8 |
| --- | ---: | ---: | ---: | ---: |
| Seed 200 | 4.620 | 4.615 | 5.050 | 4.564 |
| Exact ID | 0.0085 | 0.0081 | 0.0078 | 0.0077 |
| Age ≥ 75 | 1.418 | 1.457 | 2.093 | 1.438 |
| Role and age | 4.954 | 6.149 | 5.787 | 4.696 |
| Verify all | 22.58 | 22.96 | 20.30 | 22.14 |

In Atlas, spreading keys reduced the median range from 2.09 to 1.44 ms and the conjunction from 5.79 to 4.70 ms. It increased snapshot time from 20.30 to 22.14 ms. SegmentCore's conjunction took longer with this layout. No existing key or routing convention was changed.

### 50,000 records with eight prefixes

The five providers below ran with 200-row setup batches, 3.8 s of warm-up, 22 timed samples per regular query and ten full snapshots per process. SQL controls use the same data as the log engines. The results have higher match counts, different locality and a different setup from the principal 10,000-row comparison. No File run at this size was used.

| Operation | Rows | SegmentCore | Atlas | SQL Server | SQLite | Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact ID | 1 | 0.0088 | 0.0079 | 0.0997 | 0.0209 | 0.0232 |
| Age ≥ 75 | 4,758 | 13.60 | 12.85 | 7.825 | 19.09 | 20.30 |
| Role and age | 16,266 | 48.58 | 42.83 | 30.18 | 75.22 | 79.49 |
| Prefix | 1,000 | 6.389 | 5.450 | 12.86 | 1.160 | 1.379 |
| Suffix | 96 | 3.725 | 2.741 | 79.90 | 8.195 | 8.044 |
| Substring | 195 | 1.028 | 0.513 | 120.46 | 7.465 | 7.573 |
| Verify all | 50,000 | 113.00 | 115.62 | 91.89 | 71.00 | 96.66 |

| Operation | Engine | Before | After | Time | After p95 | After p50 range |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Exact ID | SegmentCore | 0.0130 | 0.0088 | 32.3% less | 0.0172 | 0.0087–0.0103 |
| Exact ID | Atlas | 0.0099 | 0.0079 | 20.2% less | 0.0098 | 0.0078–0.0105 |
| Age ≥ 75 | SegmentCore | 43.10 | 13.60 | 68.4% less | 15.65 | 13.22–14.76 |
| Age ≥ 75 | Atlas | 36.16 | 12.85 | 64.5% less | 15.39 | 12.66–13.11 |
| Role and age | SegmentCore | 85.56 | 48.58 | 43.2% less | 74.41 | 48.23–50.64 |
| Role and age | Atlas | 71.99 | 42.83 | 40.5% less | 71.50 | 41.10–43.19 |
| Prefix | SegmentCore | 125.00 | 6.389 | 94.9% less | 6.954 | 6.272–7.442 |
| Prefix | Atlas | 118.27 | 5.450 | 95.4% less | 5.910 | 4.766–5.512 |
| Suffix | SegmentCore | 124.03 | 3.725 | 97.0% less | 4.001 | 3.657–4.352 |
| Suffix | Atlas | 121.60 | 2.741 | 97.7% less | 2.946 | 2.388–2.891 |
| Substring | SegmentCore | 1.571 | 1.028 | 34.6% less | 1.247 | 1.022–1.054 |
| Substring | Atlas | 1.965 | 0.513 | 73.9% less | 0.559 | 0.509–0.524 |
| Verify all | SegmentCore | 172.58 | 113.00 | 34.5% less | 152.06 | 110.38–118.42 |
| Verify all | Atlas | 171.22 | 115.62 | 32.5% less | 159.63 | 114.38–117.66 |

The two broad reads show why a claim based on 10,000 rows needs a size limit. Each build has 3 process runs in this series.

- **4,758-row range** in order of median time — SQL Server 7.825 ms, Atlas 12.85 ms, SegmentCore 13.60 ms, SQLite 19.09 ms.
- **16,266-row conjunction** in order of median time — SQL Server 30.18 ms, Atlas 42.83 ms, SegmentCore 48.58 ms, SQLite 75.22 ms.

By median time, both log engines beat SQL Server on four of the six searches and direct SQLite on five. SQL Server led on the two broad reads. SQLite led on prefix search. Both SQL controls beat both log engines on full snapshot verification.

## Object caching

This series kept the same read-copy behavior. The warm-up and preceding verification can populate the cache. The runner neither pins weak entries nor forces collection. The cache series uses four runs per build, WriteThrough, the same 10,000 records, a 6.5 s warm-up and 65 measured regular queries per run. The numbers below are after the changes.

| Operation | SegmentCore · Metadata | SegmentCore · Strong | SegmentCore · Weak | Atlas · Metadata | Atlas · Strong | Atlas · Weak |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Known key | 0.0035 | 0.0009 | 0.0011 | 0.0034 | 0.0010 | 0.0009 |
| Exact ID | 0.0080 | 0.0047 | 0.0047 | 0.0078 | 0.0047 | 0.0047 |
| Age ≥ 75 | 1.153 | 0.615 | 0.657 | 1.795 | 0.625 | 0.645 |
| Role and age | 4.449 | 3.647 | 3.446 | 5.090 | 3.875 | 3.420 |
| Prefix | 1.527 | 1.043 | 1.272 | 1.691 | 1.249 | 1.355 |
| Suffix | 0.245 | 0.170 | 0.160 | 0.263 | 0.175 | 0.159 |
| Substring | 0.129 | 0.0481 | 0.0491 | 0.197 | 0.0484 | 0.0491 |
| Verify all | 20.70 | 18.89 | 69.76 | 21.19 | 18.45 | 65.30 |

| Mode | Engine | Operation | Before → after | After p95 | After allocation in KiB |
| --- | --- | --- | ---: | ---: | ---: |
| StrongObject | SegmentCore | Age ≥ 75 | 1.189 → 0.615 | 1.348 | 858.07 |
| StrongObject | SegmentCore | Role and age | 7.785 → 3.647 | 4.986 | 4,509.79 |
| StrongObject | SegmentCore | Verify all | 19.27 → 18.89 | 36.71 | 9,516.28 |
| StrongObject | Atlas | Age ≥ 75 | 1.172 → 0.625 | 1.445 | 858.07 |
| StrongObject | Atlas | Role and age | 7.643 → 3.875 | 5.044 | 4,509.54 |
| StrongObject | Atlas | Verify all | 21.38 → 18.45 | 35.84 | 9,516.38 |
| WeakObject | SegmentCore | Age ≥ 75 | 1.265 → 0.657 | 1.416 | 858.05 |
| WeakObject | SegmentCore | Role and age | 5.838 → 3.446 | 7.413 | 3,572.14 |
| WeakObject | SegmentCore | Verify all | 74.85 → 69.76 | 92.29 | 25,773.74 |
| WeakObject | Atlas | Age ≥ 75 | 1.231 → 0.645 | 1.469 | 858.09 |
| WeakObject | Atlas | Role and age | 6.226 → 3.420 | 6.802 | 3,413.90 |
| WeakObject | Atlas | Verify all | 61.25 → 65.30 | 87.95 | 25,567.76 |

StrongObject and WeakObject can outperform the metadata-only path on repeated queries. They still return detached copies of committed records. WeakObject can be more expensive on a full scan because a collected value must be loaded again. Check tail times and allocations when choosing a cache. The Metadata column uses the separate WriteThrough series with 80 timed queries. It does not isolate cache memory or guarantee an application hit rate.

## TCP

The TCP measurements all use SegmentCore on loopback. Each subsection measures a different API and authentication setup. The SQL measurements above use pooled or retained connections with their own engine settings. These tests do not establish a network latency ranking across equivalent protocols.

### Encoded operations over an established session

9,984 rows, an authenticated mutual-TLS connection, MessagePack command frames, a retained change journal, WriteThrough and 300 samples per operation. The serializer is used at the endpoints. The test checks exact stored bytes, all six fields, key, version and revision before reading and after replacements. The mean encoded record was 271 bytes with MessagePack and 154 with Protobuf. These sizes exclude transport framing.

| Operation | MessagePack before → after | After p95 | Protobuf before → after | After p95 |
| --- | ---: | ---: | ---: | ---: |
| Encode 128 | 0.218 → 0.220 | 0.231 | 1.275 → 1.183 | 1.421 |
| Decode 128 | 0.275 → 0.232 | 0.243 | 0.375 → 0.371 | 0.408 |
| Local bytes | 0.0037 → 0.0039 | 0.0046 | 0.0035 → 0.0036 | 0.0043 |
| Local object | 0.0064 → 0.0061 | 0.0069 | 0.0061 → 0.0057 | 0.0063 |
| Local page of 128 | 1.897 → 1.826 | 3.173 | 1.802 → 1.812 | 3.055 |
| Local replacement | 2.291 → 1.402 | 2.139 | 2.558 → 1.658 | 2.500 |
| TCP bytes | 0.0576 → 0.0625 | 0.0905 | 0.0567 → 0.0573 | 0.0809 |
| TCP object | 0.0606 → 0.0640 | 0.0867 | 0.0603 → 0.0607 | 0.0804 |
| TCP page of 128 | 1.663 → 0.616 | 0.714 | 1.650 → 0.591 | 0.672 |
| TCP replacement | 2.220 → 1.430 | 2.010 | 2.278 → 1.514 | 2.135 |

The raw local adapter enumerates the physical store. The TCP host can use a derived index containing only the shared keys. That explains why some page calls over TCP complete sooner than the trusted local path. Codec-only and local timings vary with which serializer runs first. Each build ran each serializer twice in first position and twice in second position. For example, unchanged Protobuf decoding looked much slower before balancing the orders. The balanced median moved by about 1%. For both serializers, TCP pages took 63–64% less time and replacements took 34–36% less time. Single-object TCP times stayed near 0.06 ms.

### Public typed TCP repository

10,000 rows, MessagePack, TLS and a signed JWT under a subject policy. Ordinary operations include session admission and preparation of the authorized snapshot. Deltas use a valid cursor. Every run checks the initial and final datasets, the IDs and all fields of the query results, the save revisions and the changes since the cursor. Each operation has 15 timed calls after warm-up. With 15 samples, the nearest-rank p95 is the maximum.

| Typed TCP operation | Before | After | After p95 | After MiB allocated |
| --- | ---: | ---: | ---: | ---: |
| Exact ID | 154.89 | 139.59 | 164.59 | 43.31 |
| Age ≥ 75 | 151.01 | 124.54 | 136.95 | 43.50 |
| Update existing | 147.93 | 121.29 | 129.74 | 44.77 |
| No changes | 3.067 | 3.045 | 7.792 | 1.015 |
| One changed key | 6.536 | 6.082 | 9.040 | 1.082 |

Getting one record through the typed query still takes about 140 ms and allocates over 43 MiB in the combined client and server process. Fetching encoded bytes on an open session takes about 0.06 ms. The two calls provide different services. For synchronization, use an existing change cursor where valid. Query pushdown and session reuse would require independent checks of authorization, revisions and token lifetime. Neither was enabled by this work.

### Authorization and the shared key index

These separate TLS and JWT measurements use an existing encoded session, a retained journal and three reopened rounds per build. The table compares the lazy key index with its unindexed scan control. Both enforce access policies. Each page or batch covers up to 128 items. A tenant with only 100 items returns 100. Writes replace existing values under the same keys, which exercises admission and durable persistence without generating new application values.

| Case | First page before → after | Warm page before → after | Scan page after | All visible before → after | Update before → after | Batch before → after |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 10k shared | 3.467 → 4.922 | 2.583 → 0.540 | 2.572 | 206.64 → 45.69 | 2.463 → 1.511 | 3.537 → 2.122 |
| 10k · 1 tenant | 6.393 → 5.710 | 0.605 → 0.567 | 3.870 | 50.27 → 47.92 | 3.452 → 1.901 | 4.232 → 2.620 |
| 10k · 100 tenants | 2.338 → 1.747 | 0.509 → 0.454 | 0.972 | 0.522 → 0.461 | 3.662 → 1.851 | 4.253 → 2.444 |
| 100k · 100 tenants | 10.67 → 10.10 | 0.596 → 0.578 | 7.567 | 5.527 → 4.859 | 16.21 → 1.926 | 17.65 → 2.655 |

The first shared page now pays for constructing the index, increasing from 3.47 to 4.92 ms. Reused pages took 0.54 ms, down from 2.58 ms. On 100,000 total records the median durable update fell by 88%, including with the key index disabled. The update improvement comes from avoiding a complete key inventory in the capacity check. The new exact check is still performed under the store gate and accounts for journal growth. New keys, over-budget indexes, uncertain commits and unindexed stores keep their correctness checks and fallback paths.

Each round measures 100 gets, 30 warm pages, five full visible reads, 64 durable updates and ten batches. Opening, connecting and the first page each have one observation per round. The policy runner retains its own median and percentile summaries. Payload verification includes every tenant after reopening. No remote Keycloak service, phone, bridge or wide-area network was in the timing path.

## Costs and tradeoffs

### Where time increased

These observations include noisy and order-sensitive measurements. They are worth monitoring even where the medians of the individual runs overlap.

| Observation | Median before → after | p95 before → after |
| --- | ---: | ---: |
| File exact lookup | 0.0931 → 0.0850 | 0.102 → 0.129 |
| SegmentCore strong-cache insert | 0.174 → 0.192 | 0.232 → 0.279 |
| SegmentCore strong-cache snapshot | 19.27 → 18.89 | 30.71 → 36.71 |
| Atlas strong-cache snapshot | 21.38 → 18.45 | 29.91 → 35.84 |
| Atlas weak-cache snapshot | 61.25 → 65.30 | 90.49 → 87.95 |
| MessagePack TCP byte read | 0.0576 → 0.0625 | 0.0775 → 0.0905 |
| Typed TCP one-key delta | 6.536 → 6.082 | 7.729 → 9.040 |

The strong-cache snapshot p95 is the maximum of ten samples per run and the typed delta p95 is the maximum of 15. A lower median can coexist with occasional longer waits. The Atlas membership probe moved from 0.0002 to 0.0003 ms, a single timer increment here. The most consistent measured regression was the Atlas substring query under four concurrent readers. Profile contention on that path before expanding parallelism further. For a system that values tail latency, rerun the relevant mix over longer periods before drawing a conclusion.

### Managed allocations per operation

Values are KiB allocated in the benchmark process. Lower allocations can reduce collection pressure. These counters include all managed threads, exclude the external SQL Server process and omit SQLite native allocations. They do not measure resident memory or the retained size of the search indexes.

| Operation | SegmentCore | Atlas | File | SQL Server | SQLite | Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact ID | 4.406 | 4.555 | 6.544 | 7.753 | 1.469 | 2.320 |
| Age ≥ 75 | 888.62 | 896.49 | 2,436.17 | 534.99 | 320.74 | 365.75 |
| Role and age | 3,264.01 | 3,289.45 | 8,585.17 | 1,835.33 | 1,106.67 | 1,259.63 |
| Prefix | 982.65 | 990.86 | 2,617.43 | 561.11 | 337.63 | 385.08 |
| Suffix | 26.30 | 27.22 | 58.74 | 14.69 | 8.141 | 9.648 |
| Substring | 47.13 | 48.42 | 109.06 | 21.62 | 15.05 | 17.45 |
| Verify all | 10,507.57 | 11,070.75 | 26,890.80 | 6,375.37 | 4,125.45 | 4,207.75 |
| Known key | 0.789 | 0.789 | 2.555 | 7.750 | 1.469 | 2.320 |
| Key exists | 0.0000 | 0.0000 | 0.0000 | 6.078 | 1.062 | 1.430 |
| Insert | 6.930 | 7.594 | 13.73 | 6.466 | 1.735 | 3.033 |
| Update | 9.237 | 10.06 | 16.38 | 6.500 | 1.578 | 2.227 |
| Delete | 6.954 | 7.757 | 14.13 | 4.625 | 0.727 | 1.023 |

Range allocations fell by 26% on SegmentCore and 31% on Atlas. The corresponding reductions for the broader conjunction were 25% and 29%. Both log engines still allocate more managed bytes for these reads than the client portions of the SQL controls.

### Open, reopen and storage

Medians across three processes, one observation per lifecycle operation. Sizes are reported file lengths at 9,000 remaining records after 10,000 inserts, 1,000 updates, 1,000 deletes and reopen. They include the files counted by each adapter. SQL Server file sizes were unavailable. Filesystem allocation units, external server memory, subsequent compaction and filesystem metadata are outside these counts.

| Engine | Empty init before → after | Reopen before → after | After reopen range | Bytes | Files |
| --- | ---: | ---: | ---: | ---: | ---: |
| SegmentCore | 147.50 → 159.81 | 295.99 → 478.40 | 263.27–499.54 | 7,764,204 | 21 |
| Atlas | 242.90 → 126.52 | 426.92 → 267.19 | 262.02–462.89 | 8,003,213 | 17 |
| File | 36.20 → 123.32 | 1,083.79 → 1,036.79 | 997.71–1,071.04 | 2,435,448 | 9,002 |
| SQL Server | 14.34 → 13.70 | 7.735 → 7.446 | 6.978–7.574 | — | — |
| SQLite | 38.73 → 53.89 | 9.937 → 10.83 | 10.08–11.42 | 1,941,504 | 3 |
| Dapper | 57.68 → 36.71 | 10.83 → 9.690 | 9.519–10.37 | 1,941,504 | 3 |

These operations do different work. SQL Server clears client pools and opens a connection to an already running database. InterfaceDB disposes and opens a repository including its indexes and recovery work. Startup is very sensitive to order. Here are the underlying timings, in run order.

| Observation | Before · forward / reverse / reverse | After · forward / reverse / forward |
| --- | ---: | ---: |
| File init | 125.47 / 36.20 / 35.28 | 130.04 / 35.40 / 123.32 |
| SegmentCore reopen | 507.11 / 295.99 / 276.47 | 478.40 / 263.27 / 499.54 |
| Atlas reopen | 261.67 / 437.04 / 426.92 | 262.02 / 462.89 / 267.19 |

Compare like positions. SegmentCore reopened in 507 ms before versus 478–500 ms after when first among the log engines, and in 276–296 versus 263 ms when second. The aggregate 296 → 478 ms does not establish a startup regression. The File init and Atlas reopen medians are similarly affected. All outliers are retained, including the slow SQL Server initialization in the first baseline four-writer run.

## Changes behind the measurements

Sampling the range workload highlighted physical record reads, object reconstruction, deserialization and repeated revision observations. A second profile of the conjunction still showed substantial time decoding records. These were exploratory traces with different workloads. The timing claims above use unprofiled runs of identical workloads for each comparison.

- **Both log engines** use a shared, bounded reader. It fetches the first indexed candidate individually, then reads windows in physical order where possible and restores requested order. For eligible small records the maximum is 256 keys per worker, up to eight workers and 2,048 keys, subject to lower provider and machine limits. Parallel processing starts at 192 entries. The first item of a physical scan is still delivered before starting parallel decoding of the rest.
- **Safety boundaries** limit wider reads to compatible decoders and lifecycle implementations. Large observed records, legacy typeless reads, field decryption, incompatible custom implementations and single-worker profiles keep conservative windows. A record larger than 4 KiB can keep subsequent windows at 64 keys or fewer until reopen, including after a rejected write. Worker tasks finish before handing results to the application. Full scans preserve the storage provider's membership rules. Committed cache values are copied, and weak hits remain pinned through copying.
- **Physical reads** reduce temporary locator arrays and use bounded, coalesced reads for eligible small spans. A worker can block on a synchronous read up to the configured limit, capped at 4 MiB. Large or sparse spans keep the asynchronous path. Cancellation and frame validation remain in place. Wider reads can spend CPU, read ahead or use more working memory than a sequential consumer needs.
- **Serialization** reuses a bounded, already validated type header and version per MessagePack serializer. A miss still resolves and checks the type. Empty encrypted-field maps are initialized only on demand. Previously observed revisions avoid a redundant lock. Write-side revision checks and locks remain intact.
- **TCP** uses exact primary-key membership for capacity decisions, with a complete count when the bounds are inconclusive. A shared-only key index uses the existing per-store budget and eviction policy. Authorization still runs for each operation. The typed path reuses one codec per repository and avoids unnecessary context construction for non-contextual serializers. It retains field encryption and revision checks.
- **Deliberately omitted** a wider 4,096-key read window, experimental changes to splitting work within a hot Atlas group and an alternative conjunction strategy. The trials did not establish a reliable general benefit. The only new public SegmentCore member is the additive `ContainsKeyAsync` membership check. No database format, cache visibility rule, notification contract, conflict rule, authentication requirement, durability default or SQL index was changed for a timing win.

## Evidence and reproduction

The host was Windows 10 Pro build 19045 on an AMD Ryzen 9 3950X with 16 cores, 32 logical processors and about 32 GiB of memory. Tests used .NET SDK 10.0.403, runtime 10.0.14, Release, default tiered compilation, a local SQL Server 2022 Developer 16.0.1000.6 instance and SQLite 3.53.4. Both SQL Server and the benchmark ran on this machine. Microsoft.Data.SqlClient was 7.1.1. Dapper 2.1.89 and direct SQLite used the same underlying SQLite version.

The starting tree was `8381d5e9` plus the earlier review changes, with 65 modified or new files. The reference and optimized builds used frozen product binaries. The main harness and SQL dependencies have matching hashes across each pair. The final Release output matches the measured core, SegmentCore, Atlas and TCP assemblies byte for byte. Typed and grouped-write workloads used additional matched runner builds. The measurements compare two development builds. No released NuGet binary was substituted for the starting build.

- For the main series each process created fresh stores. The three baseline runs preceded the three optimized runs. Normal engine order was File, SegmentCore, Atlas, direct SQLite, Dapper and SQL Server. The main measurement used MetadataOnly, the mutation WAL, four SegmentCore stripes, explicit flush and no background maintenance on the log stores. The fixture disables notifications, watchers and telemetry. SQLite kept open connections. SQL Server used a pooled connection per operation. The OS cache was not flushed.
- Before timing, each provider exercised all six queries for at least 6.5 s. Each regular shape had five additional warm-ups and 65 measured calls. The other main probes measured 1,000 known-key reads, 2,000 existence checks, ten snapshots, and the insert, update and delete counts above. Queries verified the result count and a checksum consuming all six fields. Snapshot checks compared every key and all fields after seeding and reopening and after mutations and reopening. Reopen, count, changed fields and deleted-key absence were required to pass.
- The summary uses the median of process-level statistics. Within each raw-sample run, p50 and p95 use nearest rank. The policy benchmark instead uses its own upper-middle median and floor-index percentile. One observation has no reported tail statistic. No run was removed to improve a ranking.
- The unchanged SQL Server control moved from 0.125 to 0.110 ms for an exact lookup and from 0.260 to 0.230 ms per insert. Direct SQLite range time moved from 1.128 to 1.202 ms. Differences around or below 10% need caution. This threshold is descriptive. No confidence intervals, production service objective or statistical significance are implied.
- See the [runner guide](../StorageBenchmarks.Transactions/ProductionGate/SQL_COMPARISON.md) for flags, validation and configuration. Use a dedicated test database and separate temporary storage. Run one job at a time with no simultaneous test builds. Each SQL Server run uses its own table and disposes it.

### Validation

Latest full result for each of 11 Windows Release projects combined — 1,806 passed, 13 platform skips and zero failures. The first complete pass had 1,805 passes, 13 skips and one timeout waiting for a File peer to publish history. The 15-second deadline was unchanged. After adding failure diagnostics, all 24 focused repeat cases and the entire 369-case transport repository suite passed. The timeout remains unexplained. The 13 skips cover Unix permissions, case-sensitive paths and directory links. All 50 integration checks, the materialization self-test, the 44-project public source check and the quick SegmentCore pilot passed. The pilot verified 2,100 records after compaction, checkpoint, backup, restore and index rebuild.

| Release test project | Passed | Skipped | Failed |
| --- | ---: | ---: | ---: |
| InterfaceDb.Tests | 435 | 10 | 0 |
| Idb.Analyzers.Tests | 31 | 0 | 0 |
| InterfaceDB.Storage.SegmentCore.Tests | 227 | 2 | 0 |
| InterfaceDB.Authentication.Tests | 86 | 0 | 0 |
| InterfaceDB.Transport.Tests | 307 | 0 | 0 |
| InterfaceDB.Repositories.Tests | 49 | 0 | 0 |
| InterfaceDB.ConflictResolution.Tests | 30 | 0 | 0 |
| InterfaceDB.StorageMigrations.Tests | 95 | 1 | 0 |
| InterfaceDB.Storage.Atlas.Tests | 147 | 0 | 0 |
| InterfaceDB.Transport.Repositories.Tests | 369 | 0 | 0 |
| InterfaceDB.Serialization.Protobuf.Tests | 30 | 0 | 0 |

The calculation checked 76 primary JSON results, covering 502 paired metrics and 3,060 individual measurements. The accompanying local evidence bundle includes a SHA-256 input inventory, raw process reports, individual statistics, paired metrics, a Python recalculation script and an offline explorer.

The Release build reported NU1903 on the transitive Microsoft.Bcl.Cryptography 10.0.2 dependency. Address the [Microsoft advisory](https://github.com/advisories/GHSA-jhxf-6qff-p2jg) and rerun release checks before publishing. Dependencies were kept constant in this comparison. These performance tests do not qualify a release for live identity providers, mobile devices, slow or cold media, physical power loss or sustained production traffic.

## What to measure next

1. Profile the 50,000-row conjunction under concurrent readers, including physical locality, individual window times, collection pauses and time waiting for the index lock. Preserve full-object and reopen checks.
2. Evaluate query execution within an authorized TCP partition before transferring payloads. Require matching predicate semantics, denied access tests, valid cursor behavior and unchanged write-conflict handling.
3. Test mixed readers and writers on slower storage and lower-core devices. Compare startup at matched process positions, and repeat with realistic payload sizes, background maintenance, encryption and application subscribers enabled.
