<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Pagination measurements

[Choose a strategy](pagination-strategies.md) · [Page a query](query-pages.md) · [Read the counters](query-providers.md#read-the-diagnostics)

These measurements cover the 1 January 2027 source build on one Windows workstation. Use them to choose which paths to try on your data. They measure embedded, in-memory repository calls, including page construction and loading the returned entities. They exclude disk durability, TCP, production embedding models and cross-database comparisons. Earlier [database performance results](performance-results.md) remain separate.

**Start with automatic planning.** Seek was inexpensive for browsing a broad ordered interval. Position was useful for direct jumps. Retention paid off when the user returned to a ranked selection. Forcing five index strategies on a mixed search made the first request slower.

## Page 50 of an ordered list

Each request returns 20 of 4,096 rows sorted by ID. Times in the first four columns are median microseconds (µs). A **fresh** jump has no prior bookmark. A **reused** jump supplies the first page's bookmark and requests page 50. All rows have already been indexed.

| Final strategy | First | Next | Fresh jump | Reused jump | Reused jump p95 | Keys on reused jump | First window estimate |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Ordered seek | 64.5 | 69.4 | — | — | — | — | 1,004 B |
| Position | 64.9 | 58.9 | 50.1 | 57.2 | 64.6 µs | 20 | 768 B |
| Sparse checkpoints | 781.7 | 60.7 | 515.7 | 78.6 | 87.3 µs | 104 | 8,320 B |
| Offset | 63.6 | 62.0 | 167.1 | 247.9 | 331.1 µs | 1,001 | 768 B |
| Retained results | 2,767.5 | 55.0 | 2,656.3 | 43.1 | 48.2 µs | 20 | 1,000,192 B |

* Position examined the 20 delivered entries after locating the starting rank. Tree comparisons for locating the rank are separate from `KeysExamined`. Ordered seek carries no absolute rank.
* Checkpoints landed after matching record 896, skipped 84 matches and read 20. Offset skipped 980 and read 21 including lookahead. Checkpoint construction read the whole order once.
* The fastest repeated jump used the most window memory. The window estimates exclude shared indexes, the plan cache and application objects. A new seek page can create another boundary window. The other four strategies reused the original window.

## Which index fits the query

Each row below runs with automatic selection. **First** starts a new search on a warmed store. **Next** uses its token. Time is in µs. The key count includes lookahead or work across branches. The exact vector selection measured all eligible coordinates before choosing neighbours.

| Workload | Matches | Automatic first path | First median | First p95 | Next median | First keys |
| --- | ---: | --- | ---: | ---: | ---: | ---: |
| ID order | 4,096 | Seek | 63.5 | 76.5 | 61.9 | 21 |
| Category equality | 128 | Retain | 181.4 | 208.5 | 53.5 | 128 |
| Narrow ID range | 120 | Retain | 160.9 | 210.1 | 54.1 | 120 |
| Broad price range | 1,280 | Seek | 119.1 | 168.5 | 96.4 | 21 |
| Ordinal code prefix | 1,000 | Seek | 90.7 | 107.3 | 84.2 | 21 |
| Ordinal suffix | 409 | Seek | 125.4 | 163.7 | 149.1 | 207 |
| Ordinal substring | 180 | Seek | 325.7 | 485.3 | 181.4 | 1,012 |
| Common word | 3,781 | Seek | 96.0 | 177.8 | 91.8 | 22 |
| Less common word | 315 | Retain | 409.1 | 497.8 | 56.9 | 315 |
| Nearest 100 | 100 | Retain | 1,320.0 | 1,495.9 | 60.7 | 4,096 |
| Five indexes | 63 | Retain | 259.6 | 315.3 | 75.3 | 138 |

**Equality, range and prefix.** Requiring position on the matching display order took 90.9 µs for equality, 113.1 µs for the broad range and 89.5 µs for the prefix. Position and seek can share one contiguous interval with the filter. When only a few results match, a small retained posting avoids building an order just for that search. If the same order is already maintained, try position or seek.

**Suffix and substring.** These do not form one interval in forward code order. The substring query examined 1,012 keys with automatic seek, taking 325.7 µs on the first page and 181.4 µs on the next. Retaining the matching posting took 292.4 µs and 53.5 µs. For the suffix, seek had a cheaper first page (125.4 µs versus 490.2 µs) and retention had a cheaper Next (54.8 µs versus 149.1 µs). Compare the first-page cost with how many pages users typically read.

**Full text.** Retaining the common word took 5,836.2 µs on the first page and an estimated 1,286,308 B for the window. Ordered probing touched 22 keys. A fresh numbered jump for that word used checkpoints, taking 1,209.8 µs and retaining about 7,612 B. The less common term needed 273 key probes to fill a seek page. With a ready order, explicit seek took 147.2 µs initially and 175.0 µs on Next. Retention made the later read cheaper. The [automatic thresholds](pagination-strategies.md#how-automatic-selection-works) also consider whether the order needs building.

**Vector.** The first 20 of 100 neighbours required one query embedding and 4,096 distance evaluations. Next performed zero of each. A test cursor over the same exact selection delivered five batches of 20. The first page took 1,448.7 µs with that adapter and 1,374.7 µs with forced ordinary retention. Batching alone did not reduce distance work. An optional tie-aware final partitioner took 1,365.5 µs on these distinct scores and added 52 B to the window estimate. Treat small differences as timing noise.

## Compare index strategies with the same final page

Here `CombinedResults().Use<RetainedResultStrategy>()` stays fixed. Each column changes how the engine obtains candidates from the indexes. These are warm first-page medians in µs, including the work of building the final selection. A dash marks a combination outside the test. The last three columns force the same rule on every applicable input through `Indexes().Use<T>()`.

| Input | Automatic | Retained input | Seek input | Positional input |
| --- | ---: | ---: | ---: | ---: |
| Category equality | 182.3 | 187.7 | 262.1 | 239.0 |
| Narrow ID range | 161.6 | 696.5 | 985.8 | 819.2 |
| Broad price range | 2,180.7 | 2,071.2 | 2,763.7 | 2,526.8 |
| Ordinal code prefix | 795.5 | 864.5 | 937.5 | 864.8 |
| Ordinal suffix | 490.2 | 512.8 | — | — |
| Ordinal substring | 292.4 | 335.0 | — | — |
| Common word | 5,836.2 | 5,804.6 | 6,081.7 | — |
| Less common word | 395.2 | 398.0 | 817.1 | — |

For the narrow range, the automatic plan visited 120 keys. Forcing separate access to both bounds raised that to 4,336. For the less common word, scanning an order as an input still had to find every eligible result before the engine could retain it. A live seek at the **final** stage can stop after finding a page and its lookahead. Start by setting only the final policy if the application needs a specific consistency or navigation model. Override an individual input when its measured cost warrants it.

## Five-index search

The query required a category, a price bound and an ordinal code prefix. It combined a word search with the nearest 60 neighbours, removed overlaps and sorted by ID. All policies had the same 96 eligible candidates, 63 final matches and 20 first-page identities. Next performed zero distance evaluations.

| Policy | First median | Next median | First key visits | First allocated bytes |
| --- | ---: | ---: | ---: | ---: |
| Automatic | 259.6 µs | 75.3 µs | 138 | 97,960 |
| Force retained final, leave inputs automatic | 255.5 µs | 76.2 µs | 138 | 100,208 |
| Force retained input sets | 1,230.8 µs | 91.3 µs | 7,528 | 299,704 |
| Five explicit rules | 1,876.9 µs | 115.0 µs | 7,528 | 138,816 |

The automatic path used a selective input and checked the other conditions on the smaller population. The explicit rules used retained category and word matches, a positional price index, an ordered prefix and a native vector preference that fell back to exact selection. Requiring separate access to the broad price and prefix indexes added thousands of key visits. The example in the [configuration guide](pagination-strategies.md#choose-five-indexes-in-one-query) demonstrates control over those choices. A selective input plus a full eligibility check was faster on this workload.

## Setup and writes

A new order must read the indexed rows and construct its layout. In three first-use samples per configuration, median times for initial ID ordering were 3.38 ms with seek and 2.52 ms with position. First-use samples include compilation and setup variation. They illustrate the scale of the initial cost. The warm tables above exclude that first use.

In a separate memory repository with just ID and price, every batch changed the price on 64 records. The maintained order was price followed by ID. The table reports elapsed batch time and allocations divided by 64, across 189 batches per configuration.

| Resident layout | Median µs per update | p95 µs per update | Median allocated bytes per update |
| --- | ---: | ---: | ---: |
| No page layout | 4.20 | 5.83 | 1,269 |
| Ordered seek | 6.48 | 8.70 | 1,509 |
| Position | 6.42 | 8.95 | 1,509 |

The median overhead per change to a sort key was 2.28 µs for seek and 2.22 µs for position. Both added 240 allocated bytes per changed row. Updating an unrelated field does not require moving that entry. Avoid speculative orders on a write-heavy database. The engine builds layouts on demand and keeps at most eight per store.

## Comparison with the preceding source build

The reference was captured before this pagination change in the same working tree. The checks alternated the two binaries in matched pairs and used the same seed within a pair. Each time change is the median of the **paired percentage changes** in elapsed time. A positive value is slower. The two timing columns are separate medians across processes, so their ratio can differ from the paired statistic.

### Automatic paging

The paired run used the same 11 searches as the matrix, with no strategy overrides. Six pairs of processes each ran five warm-ups and 15 measured rounds per query. The matrix above compares policies on the new build in separate runs. Compare times within each table.

| Workload | First before µs | First after µs | First change | Next before µs | Next after µs | Next change |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| ID order | 48.50 | 48.60 | −0.20% | 55.60 | 55.55 | −0.17% |
| Category equality | 159.45 | 145.60 | −2.75% | 57.10 | 49.55 | −1.34% |
| Narrow ID range | 129.20 | 128.15 | −0.20% | 48.55 | 49.85 | +1.66% |
| Broad price range | 476.25 | 83.15 | −82.42% | 88.20 | 81.70 | −7.08% |
| Ordinal code prefix | 194.35 | 72.60 | −62.15% | 76.55 | 75.30 | −3.38% |
| Ordinal suffix | 94.80 | 99.15 | +2.09% | 121.55 | 127.85 | +4.15% |
| Ordinal substring | 202.35 | 209.00 | +1.45% | 144.20 | 149.20 | +3.78% |
| Common word | 5,219.00 | 65.95 | −98.72% | 71.50 | 72.55 | +5.03% |
| Less common word | 346.30 | 347.95 | +0.48% | 52.00 | 52.15 | +1.49% |
| Nearest 100 | 661.70 | 662.65 | −0.02% | 53.10 | 55.75 | +4.79% |
| Five indexes | 795.65 | 207.90 | −74.25% | 72.50 | 75.05 | +2.23% |

The broad price range and the prefix went directly to their lower bound, each reading 21 keys on the first page. Mixed search went from 4,411 to 138 key visits and from 553,320 to 97,824 allocated bytes. The common-word search changed from retaining 3,781 matches to a live seek over 22 keys. On Next, live seek used 23 key visits instead of 20 and allocation rose from 33,232 to 41,516 bytes. Concurrent writes can now affect later pages for this query. Request `PageConsistency.Stable` to retain the original selection or receive a stale-bookmark error.

Some Next calls took longer. For example, the suffix Next call was slower in all six pairs, by 0.58% to 6.41%, with the same 210 key visits. The common-word Next readings ranged from 24.65% faster to 24.10% slower. Treat small median changes as inconclusive when individual runs disagree.

### Ordinary reads and writes

| Ordinary operation | Before µs | After µs | Median paired change | Bytes before and after |
| --- | ---: | ---: | ---: | ---: |
| First exact match | 3.250 | 3.326 | +1.29% | 2,160 |
| Ten prefix matches | 17.308 | 17.425 | −0.27% | 9,928 |
| Twenty range matches | 30.720 | 31.323 | +0.86% | 18,872 |
| All word matches | 551.750 | 562.350 | +1.80% | 350,440 |
| First vector result | 560.220 | 577.800 | +1.98% | 457,984 |
| Twenty vector results | 592.190 | 600.600 | −0.53% | 480,648 |
| Update without page order | 3.843 | 3.917 | −0.26% | 1,277 |
| Update with existing seek order | 5.968 | 5.962 | −0.45% | 1,517 |

Each ordinary read used six process pairs with five warm-up and 21 measured rounds per process. The write comparison used 14 process pairs with eight warm-up and 63 measured batches each. It used the API common to both builds. The prior build already maintained a seek order. Allocations were unchanged at the median. In the update case without an order, 7 of the 14 pairs ran slower, with individual changes from −9.53% to +9.29%. The first exact read took longer in all six pairs, by 0.31% to 4.40%. Recheck small differences on a quiet machine before drawing release conclusions.

## Method and limits

* Windows build 19045, AMD64, .NET 10.0.14, Release, tiered compilation off. The runtime processor count was set to four. Other applications could run on the same workstation. The test did not reserve cores or subtract an assumed background load.
* The paging matrix tested 11 workloads and 77 applicable query and policy combinations. Three runs used seeds 23, 67 and 141. For each combination there was one first-use query, four warm-up rounds and 21 measured rounds per run. Medians and nearest-rank p95 use 63 warm observations per step. Across first-use and warm steps there were 18,123 timed page reads. Scenarios and policy order were shuffled. Each policy had its own store. Within a round the calls used first, next, bookmarked jump and fresh jump where supported.
* Each timed page was checked against an independent ordered ID list, expected navigation availability and model work. The stopwatch excluded fixture setup and assertions. Allocation deltas used `GC.GetTotalAllocatedBytes(true)`. These are process-wide allocations. Window bytes come from the engine estimate. The study capped one principal at four windows, 10,000 hits and 12 MiB to bound test memory.
* IDs ran from 1 through 4,096. Category was `id % 32`, price was `id % 128` and code was `Code` followed by the five-digit ID. Text contained the ID and either `gaming` on multiples of 13 or `office` otherwise. A deterministic 16-dimensional Euclidean model repeated the ID in every coordinate. The query vector was zero.
* Equality used category 7. Price ranged from 80 inclusive to 120 exclusive. The narrow range used IDs 3,901–4,020. String probes used prefix `Code01`, suffix `7` and substring `12`. The five-index filter combined category 7, price below 100 and prefix `Code0`. The score and distribution are synthetic. Production latency depends on actual dimensions, selectivity, writes, concurrent users and storage.

[Strategy guide](pagination-strategies.md) · [Inspect the counters](query-providers.md#read-the-diagnostics) · [All documentation](README.md)
