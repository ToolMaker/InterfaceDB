# Earlier database and cache tables · through 24 December 2026

[27 December comparison](tcp-comparison-20261227.md) · [25 December concurrent tests](tcp-comparison-20261225.md) · [Performance archive](performance-archive.md) · [Project overview](../README.md)

These tables preserve the earlier README results. The studies used different builds, datasets and protocols. Each section describes the settings in effect at the time.

## Database performance

[24 December 2026 · 20 network profiles](tcp-comparison-20261224.md). One caller, 10,000 records and one measured pass per profile. Writes include serialization or parameter binding through acknowledgement. Reads include materializing the results in the application. Both include the network. Figures are median milliseconds per operation. Lower is better. A dash marks an unmeasured operation.

Of the three databases shown below, SegmentCore returned the 20 suffix matches fastest and saved 200 edits fastest. SQL Server with Dapper led exact and range reads. MongoDB led the 200-record insert. Add two searches after the edit and SQL Server finishes first.

| Operation · ms | InterfaceDB SegmentCore | SQL Server | MongoDB |
| --- | ---: | ---: | ---: |
| Exact search | 0.834 | **0.451** | 0.462 |
| Range returning 948 records | 7.691 | **3.480** | 7.483 |
| Ordinal suffix returning 20 records | **1.109** | 2.778 | 5.308 |
| Insert 200 records | 14.151 | 20.685 | **11.079** |
| Update 200 records | **12.535** | 15.247 | 26.351 |
| Update 200, then run two searches | 21.389 | **19.151** | 31.790 |

These medians use native SegmentCore, MessagePack, a saved index checkpoint and password login per TLS connection. SQL Server used Dapper and a table-valued parameter for the edits, and bulk copy for inserts. The last row gives the median total for eight sequences after warm-up. Each sequence includes the update, the exact lookup and the range query. MongoDB used ordered writes with journal acknowledgement. Those writes can succeed individually within a batch.

<details>
<summary>All 20 profiles · reads, writes and batch throughput</summary>

`iDB` means InterfaceDB. MP is MessagePack and PB is Protobuf. The four native profiles all keep records in durable SegmentCore storage. `saved` adds an encrypted restart checkpoint to the in-memory index. `memory` rebuilds the index. The HTTPS rows use a separate gateway. Compare File and Atlas with SegmentCore over HTTPS to keep that network path the same.

**Reads in ms.** The numbers in the headings are result counts. Prefix and suffix use ordinal comparisons. Each provider used declared indexes or the closest equivalent. Plans and text semantics vary.

| Provider | Key | Exact | Range 948 | Prefix 1,000 | Suffix 20 | Contains 39 | Two filters 3,251 | All 10,000 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB SegmentCore · MP · saved | 0.493 | 0.834 | 7.691 | 6.981 | 1.109 | 1.353 | 19.512 | 61.077 |
| iDB SegmentCore · PB · saved | 0.590 | 1.008 | 8.603 | 8.575 | 1.264 | 1.735 | 21.657 | 59.704 |
| iDB SegmentCore · MP · memory | 0.522 | 0.894 | 13.491 | 7.664 | 1.290 | 1.458 | 22.941 | 65.922 |
| iDB SegmentCore · PB · memory | 0.556 | 0.916 | 8.924 | 8.892 | 1.384 | 1.679 | 22.119 | 61.369 |
| iDB SegmentCore · HTTPS | 0.493 | 0.586 | 9.372 | 8.164 | 0.975 | 1.658 | 25.734 | 83.841 |
| iDB Atlas · HTTPS | 0.471 | 0.547 | 8.738 | 7.873 | 1.008 | 1.656 | 26.190 | 82.203 |
| iDB File · HTTPS | 0.429 | 0.580 | 12.743 | 14.625 | 0.891 | 1.347 | 33.109 | 133.318 |
| SQL Server · ADO.NET | 0.433 | 0.483 | 4.041 | 4.469 | 3.070 | 2.846 | 10.717 | 33.647 |
| SQL Server · Dapper | 0.405 | 0.451 | 3.480 | 3.533 | 2.778 | 2.456 | 8.616 | 31.331 |
| SQL Server · bulk copy | — | — | — | — | — | — | — | — |
| PostgreSQL | 0.317 | 0.351 | 2.756 | 2.442 | 1.497 | 1.923 | 6.161 | 18.295 |
| MySQL | 0.268 | 0.284 | 2.674 | 3.013 | 3.608 | 3.985 | 8.500 | 17.199 |
| MongoDB | 0.430 | 0.462 | 7.483 | 4.519 | 5.308 | 6.288 | 15.196 | 40.480 |
| RavenDB | 0.523 | 0.557 | 18.801 | 24.530 | 9.031 | 104.422 | 79.994 | 88.910 |
| CouchDB | 1.236 | 1.257 | 257.957 | 276.379 | 2,514.217 | 2,654.706 | 1,723.122 | 1,527.393 |
| Couchbase Server | 0.258 | 0.275 | 44.327 | 23.106 | 25.780 | 27.325 | 125.437 | 211.381 |
| SQLite · HTTPS | 0.485 | 0.545 | 7.097 | 6.670 | 1.706 | 2.103 | 20.925 | 61.711 |
| SQLite · Dapper · HTTPS | 0.459 | 0.491 | 7.160 | 6.699 | 1.668 | 2.087 | 21.463 | 57.661 |
| LiteDB · HTTPS | 0.542 | 0.608 | 10.664 | 8.055 | 24.819 | 18.488 | 26.258 | 85.779 |
| Couchbase Lite · HTTPS | 0.506 | 0.568 | 12.630 | 10.581 | 3.530 | 3.809 | 35.488 | 124.102 |

**Writes in ms and throughput in records per second.** For writes, the timer starts after the caller builds the inputs and includes serialization or parameter binding. Throughput covers the entire batch phase. It is separate from the median latency.

| Provider | Insert 1 | Update 1 | Delete 1 | Exists | Miss | Insert 200 | Objects/s in batches |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB SegmentCore · MP · saved | 8.946 | 9.663 | 8.760 | 1.308 | 0.423 | 14.151 | 12,054 |
| iDB SegmentCore · PB · saved | 9.174 | 9.199 | 8.572 | 1.410 | 0.438 | 15.202 | 10,599 |
| iDB SegmentCore · MP · memory | 9.473 | 10.205 | 9.316 | 1.447 | 0.409 | 13.855 | 12,502 |
| iDB SegmentCore · PB · memory | 9.196 | 9.473 | 8.761 | 1.415 | 0.498 | 13.276 | 12,000 |
| iDB SegmentCore · HTTPS | 7.612 | 7.627 | 7.868 | 0.376 | 0.348 | 33.947 | 5,235 |
| iDB Atlas · HTTPS | 7.535 | 7.691 | 7.319 | 0.371 | 0.373 | 13.677 | 7,780 |
| iDB File · HTTPS | 18.477 | 18.757 | 11.879 | 0.312 | 0.344 | 1,429.518 | 135 |
| SQL Server · ADO.NET | 7.007 | 7.301 | 7.654 | 0.441 | 0.407 | 76.626 | 2,645 |
| SQL Server · Dapper | 6.191 | 7.057 | 20.263 | 0.423 | 0.398 | 52.429 | 3,234 |
| SQL Server · bulk copy | — | — | — | — | — | 20.685 | 6,721 |
| PostgreSQL | 3.547 | 3.576 | 3.565 | 0.292 | 0.301 | 8.913 | 19,863 |
| MySQL | 12.056 | 13.910 | 14.274 | 0.240 | 0.233 | 22.950 | 5,021 |
| MongoDB | 3.710 | 4.027 | 3.844 | 0.379 | 0.343 | 11.079 | 16,993 |
| RavenDB | 16.286 | 15.291 | 15.357 | 0.438 | 0.391 | 22.747 | 7,101 |
| CouchDB | 16.577 | 17.712 | 16.441 | 1.188 | 1.276 | 39.694 | 4,936 |
| Couchbase Server | 0.306 | 0.287 | 0.294 | 0.231 | 0.181 | 11.329 | 10,316 |
| SQLite · HTTPS | 7.982 | 7.899 | 9.245 | 0.419 | 0.450 | 15.904 | 11,200 |
| SQLite · Dapper · HTTPS | 7.095 | 7.121 | 7.103 | 0.389 | 0.415 | 41.411 | 4,575 |
| LiteDB · HTTPS | 0.630 | 0.701 | 0.681 | 0.484 | 0.423 | 34.042 | 5,680 |
| Couchbase Lite · HTTPS | 0.548 | 0.566 | 0.572 | 0.382 | 0.389 | 12.589 | 13,475 |

The native path used a shared partition over TLS without at-rest record encryption. It does not price JWT or tenant isolation. The servers used different persistence and transport settings. For example, Couchbase Server used private networking without TLS. [Check every configuration and sample size](tcp-comparison-20261224.md#reproduction-conditions) before choosing a provider.

</details>

<details>
<summary>After the edit · 200 updates followed by two searches</summary>

Median milliseconds across the eight measured sequences. Each sequence changed which records qualified for the range. The combined time includes the next exact search and the next range search. The fastest and slowest columns are full sequence times.

| Provider | Save 200 | Next exact | Next range | Combined | Fastest wave | Slowest wave |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB SegmentCore · MP · saved | 12.535 | 4.338 | 4.641 | 21.389 | 20.061 | 38.361 |
| iDB SegmentCore · PB · saved | 13.832 | 4.767 | 5.871 | 25.469 | 21.669 | 36.111 |
| iDB SegmentCore · MP · memory | 12.614 | 3.099 | 4.106 | 20.098 | 18.652 | 24.447 |
| iDB SegmentCore · PB · memory | 12.603 | 4.234 | 4.149 | 21.527 | 19.753 | 34.971 |
| SQL Server · Dapper | 15.247 | 0.665 | 3.121 | 19.151 | 17.852 | 25.241 |
| MongoDB | 26.351 | 0.556 | 4.836 | 31.790 | 30.893 | 32.581 |

The saved MessagePack profile took 12.535 ms to save, against 15.247 ms for Dapper. When both reads are included, the same two profiles took 21.389 and 19.151 ms. See the [end-to-end comparison](tcp-comparison-20261224.md#saving-edits-and-then-searching).

</details>

<details>
<summary>Index startup, first result and actual lookup calls</summary>

One observation per profile after clean shutdown, with a possibly warm filesystem cache. Times in ms, space in MiB. Client time includes login, server query and materialization. The first server query is part of the client total.

| Profile | Saved MiB | Host close | Store open | Index store open | First server query | Client to first result |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB SegmentCore · MP · saved | 1.11 | 45.57 | 231.75 | 36.62 | 201.70 | 788.49 |
| iDB SegmentCore · PB · saved | 1.11 | 47.67 | 206.09 | 39.03 | 241.99 | 920.42 |
| iDB SegmentCore · MP · memory | 0.00 | 5.46 | 217.83 | 0.39 | 324.83 | 908.50 |
| iDB SegmentCore · PB · memory | 0.00 | 4.70 | 223.76 | 0.38 | 297.28 | 939.02 |

A separate trace checked which property indexes ran after the edits. Its result counts differ from the main read pass. Culture-sensitive prefix and suffix calls below did not use these text indexes.

| iDB query | Matches | Index calls | Predicates | Protocol requests |
| --- | ---: | ---: | ---: | ---: |
| Exact | 1 | 1 | Equal | 1 |
| Range | 1,133 | 1 | GreaterThanOrEqual | 2 |
| Conjunction | 3,328 | 2 | Equal, GreaterThanOrEqual | 4 |
| OrdinalPrefix | 980 | 1 | StartsWith | 1 |
| OrdinalSuffix | 20 | 1 | EndsWith | 1 |
| Contains | 38 | 1 | Contains | 1 |
| Prefix | 980 | 0 | No property index | 1 |
| Suffix | 20 | 0 | No property index | 1 |

An early range call on the newly loaded, checkpointed MessagePack setup took 280.750 ms. Later 951-row range medians were 5.619 ms with a checkpoint and 5.581 ms with memory alone. Choose checkpoints for measured restart needs. [See the restart experiment](tcp-comparison-20261224.md#index-costs-at-first-use-and-after-restart).

</details>

<details>
<summary>Embedded SQL comparisons and the cost of enabling features</summary>

A separate [Windows study on 13 December](benchmark-profiles-20261213.md) used different source and configuration. The benchmark kept durability and stale-write checks. Optional listeners, extra work and encryption were disabled for the controls. Compare results within each table.

**Embedded reads in ms.** Every adapter populated the application fields. SegmentCore and Atlas had dedicated suffix and substring indexes here. The SQL profiles used ordinary B-trees. These text comparisons include that difference.

| Query · objects | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact · 1 | 0.0180 | 0.0089 | 0.0078 | 0.0085 | 0.0948 | 0.1083 | 0.0201 | 0.0230 |
| Range · 948 | 1.2965 | 1.1384 | 1.2075 | 1.1804 | 1.7279 | 1.4505 | 1.1561 | 1.4247 |
| Combined · 3,251 | 4.7496 | 3.9481 | 3.5986 | 3.5368 | 4.6102 | 4.3605 | 4.0167 | 5.1662 |
| Prefix · 1,000 | 1.9629 | 1.6310 | 1.7874 | 1.9243 | 3.5508 | 3.4784 | 1.1139 | 1.4041 |
| Suffix · 20 | 0.2645 | 0.1946 | 0.2020 | 0.2302 | 16.1848 | 16.3925 | 1.0156 | 1.0374 |
| Contains · 39 | 0.1643 | 0.1549 | 0.1438 | 0.1585 | 24.4219 | 24.5508 | 0.9157 | 0.9269 |

**Durable inserts in records per second.** Higher is better. These runs used the WriteThrough flush strategy on SegmentCore and Atlas. Results depend on hardware and flush semantics.

| Objects per call · total | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SqlBulkCopy | SQLite |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 · 10,000 | 4,572 | 5,422 | 5,105 | 5,057 | 4,221 | 4,404 | — | 304 |
| 200 · 10,000 | 29,437 | 31,352 | 19,285 | 19,759 | 8,505 | 4,202 | 19,444 | 29,415 |
| 1,024 · 32,768 | 26,576 | 38,521 | 31,327 | 30,649 | — | — | 39,991 | 70,530 |
| 4,096 · 32,768 | 31,248 | 35,497 | 31,277 | 32,068 | — | — | 52,491 | 99,881 |

**Same volume at two different batch sizes.** Separate runs of 32,768 records, in records per second. The larger batch size also changed the warm-up population.

| Objects per call | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SqlBulkCopy | SQLite |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 256 | 25,754 | 34,748 | 30,402 | 27,819 | 23,948 | 31,799 |
| 4,096 | 26,965 | 35,741 | 29,186 | 32,148 | 52,862 | 101,271 |

**Cost of optional work.** Separate 10,000-record series at 200 per call, in records per second. Timing extends through the final subscriber when one is present. The four columns are InterfaceDB profiles.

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

Repository notifications reduced throughput by 10–24% when the handler read all fields. The separate File test ran 512 records in groups of 64. MessagePack reached 302 records/s with optional work off, 292 with notifications and 287 with all applicable features.

In a separate loopback test with JWT, TLS and per-user isolation, saving an existing MessagePack record had medians of 20.02 ms with optional work off, 20.21 with notifications and 24.22 with the full profile. The check used signed tokens and excluded a live identity provider. [Read the method and checks](benchmark-profiles-20261213.md#cost-of-optional-work).

</details>

These are measurements from the preview.23 development cycle and earlier builds. In a separate short control the 200-insert median increased 8.9% for MessagePack and 10.9% for Protobuf. The process and instrumentation differed. [See the limits and regressions](tcp-comparison-20261224.md#limits-and-regressions).

## Cache performance

[23 December 2026 · 10,000 records](memory-cache-comparison-20261223.md) · A common TLS and password benchmark used a **test-only RESP2 adapter** around InterfaceDB Memory. This measures the repository through a common cache protocol. The adapter omits the session, access and record checks in the native service. It is unsuitable for deployment.

| Cache | Single get · µs | Bulk get · µs | 4 readers · records/s | 4 writers · records/s |
| --- | ---: | ---: | ---: | ---: |
| InterfaceDB Memory | 235.9 | 617.4 | 27,226 | 16,665 |
| Redis | 127.6 | 309.7 | 24,728 | 23,033 |
| Valkey | 126.2 | 321.3 | 25,060 | 23,372 |
| Garnet | 240.7 | 374.3 | 28,908 | 26,029 |

Valkey and Redis served single keys faster. With four readers, InterfaceDB served 27,226 records/s, ahead of Redis and Valkey and behind Garnet. Lower latency and higher throughput are better. The bulk timing is per batch of up to 128. Each configuration ran once.

<details>
<summary>Cache operations over TCP · hits, misses, writes, bulk and concurrency</summary>

Redis 8.12.2, Valkey 9.2.2 and Garnet 2.2.15 used the same client and unpipelined calls as the InterfaceDB adapter. Each worker had a reusable TLS connection. Values include MessagePack encoding on writes and decoding on reads. Each provider used only a primary key here.

**Single operations.** Microseconds per call. p50 is the median. p95 is the 95th percentile.

| Store | Insert | Get | Miss | Update | Delete | Get p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| InterfaceDB | 249.1 | 235.9 | 217.4 | 248.1 | 242.7 | 285.7 |
| Redis | 129 | 127.6 | 122.2 | 124.3 | 122.1 | 182.9 |
| Valkey | 124.4 | 126.2 | 120.4 | 124.3 | 121.8 | 181.2 |
| Garnet | 270.7 | 240.7 | 225.1 | 233.5 | 226 | 334 |

**Batches.** Median microseconds per batch and records per second for the phase.

| Store | Bulk insert | Bulk get | Bulk update | Insert objects/s | Get objects/s |
| --- | ---: | ---: | ---: | ---: | ---: |
| InterfaceDB | 1,020.2 | 617.4 | 939 | 72,018 | 165,315 |
| Redis | 342.3 | 309.7 | 288.2 | 346,290 | 295,911 |
| Valkey | 322.1 | 321.3 | 291.9 | 365,411 | 290,260 |
| Garnet | 1,487.1 | 374.3 | 368 | 66,611 | 243,537 |

**Concurrency.** Latency pairs are p50 and p95 in microseconds with four workers. Rates are records per second.

| Store | Get p50 / p95 | 1 reader, objects/s | 4 readers, objects/s | 4 writers, objects/s | Insert p50 / p95 |
| --- | ---: | ---: | ---: | ---: | ---: |
| InterfaceDB | 123.5 / 212.4 | 4,117 | 27,226 | 16,665 | 164.9 / 316 |
| Redis | 150.7 / 221.4 | 7,207 | 24,728 | 23,033 | 146.5 / 230.8 |
| Valkey | 148.7 / 206.5 | 7,305 | 25,060 | 23,372 | 150.2 / 217.3 |
| Garnet | 117.4 / 207.4 | 3,929 | 28,908 | 26,029 | 116.4 / 261 |

</details>

<details>
<summary>Indexed search · InterfaceDB and Redis</summary>

Full JSON results, p50 / p95 in microseconds. InterfaceDB used property indexes. Redis used JSON and Search. Only these two configurations ran equivalent searches. The fixture used ASCII text.

| Search | Matches | Calls | InterfaceDB | Redis |
| --- | ---: | ---: | ---: | ---: |
| Exact ID | 1 | 64 | 265.1 / 335 | 341.2 / 739.8 |
| Numeric range | 200 | 20 | 1,235.7 / 1,851.1 | 1,387.6 / 2,450.8 |
| Prefix | 100 | 40 | 1,425 / 1,628 | 912 / 1,452.2 |
| Suffix | 100 | 40 | 725.6 / 834.8 | 923.9 / 1,094.1 |
| Team equality | 157 | 26 | 986.5 / 1,393.2 | 1,206.3 / 1,574.5 |

InterfaceDB had the lower median for exact ID, range, suffix and team equality. Redis was faster on prefix. This is a separate workload from key lookups.

</details>

<details>
<summary>Background writes, synchronous persistence and restart</summary>

Times in milliseconds. The first timing column is per insert. The remaining times cover 512 individual inserts or 8,976 batched inserts. The extra wait follows the last reply. The last column includes that wait. Providers use different confirmation rules.

**Background persistence.** The InterfaceDB adapter sends writes to SegmentCore and waits for its pending work to drain. The other three servers use append-only log mechanisms.

| Store | 1 insert p50 | 512 replies | Extra wait | Bulk replies | Extra wait | Bulk through confirmation | Bulk objects/s confirmed |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| InterfaceDB | 0.266 | 144.85 | 2,961.22 | 78.07 | 518.58 | 596.65 | 15,044 |
| Redis | 0.135 | 83.43 | 910.78 | 28.87 | 971.08 | 999.95 | 8,976 |
| Valkey | 0.146 | 91.84 | 1.95 | 30.87 | 0.31 | 31.18 | 287,857 |
| Garnet | 0.251 | 135.89 | 8.06 | 69.16 | 2.37 | 71.54 | 125,474 |

**Confirmation in the reply.** A reply includes the configured persistence step.

| Store | 1 insert p50 | 512 replies | Extra wait | Bulk replies | Extra wait | Bulk through confirmation | Bulk objects/s confirmed |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| InterfaceDB | 6.522 | 3,425.45 | 0.9 | 683.44 | 0.78 | 684.22 | 13,119 |
| Redis | 6.29 | 3,284.29 | 2.42 | 500.46 | 0.42 | 500.88 | 17,920 |
| Valkey | 6.203 | 3,222.58 | 2.09 | 470 | 0.26 | 470.27 | 19,087 |
| Garnet | 0.553 | 298.12 | 1.69 | 430 | 0.06 | 430.07 | 20,871 |

**Restart verification.** Records verified after killing and reopening each process once confirmation had completed. This did not test power loss or a crash during a pending write.

| Provider | After background persistence | After synchronous persistence |
| --- | ---: | ---: |
| InterfaceDB | 9,872 | 9,872 |
| Redis | 9,872 | 9,872 |
| Valkey | 9,872 | 9,872 |
| Garnet | 9,872 | 9,872 |

[How each server confirms persistence](memory-cache-comparison-20261223.md#acknowledgement-and-persistence-over-tcp)

</details>

<details>
<summary>In-process memory · local controls, property indexes and storage</summary>

Windows, 10,000 records. In-process controls serialize records for independent reads. The dictionary and .NET MemoryCache perform less work than a revision-aware repository. Memory-only, write-behind and confirmed backing writes offer different guarantees.

**Single operations.** Median µs unless marked p95.

| Store | Insert | Get | Miss | Update | Delete | Get p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB Memory | 3.5 | 1.3 | 0.1 | 3.1 | 1 | 3.5 |
| iDB write-behind | 2.9 | 1.3 | 0.1 | 3.1 | 1.1 | 1.8 |
| iDB write-through | 3,125.2 | 1.3 | 0.2 | 3,089.6 | 3,137.9 | 2.1 |
| iDB SegmentCore | 3,070.5 | 6 | 0.3 | 3,142.1 | 3,174.8 | 7.3 |
| iDB Memory + events | 8.2 | 1.3 | 0.1 | 9.3 | 4.2 | 3.5 |
| iDB indexed, metadata | 5.2 | 1.4 | 0.1 | 5.4 | 3.3 | 1.9 |
| iDB indexed, strong | 5.2 | 2.3 | 0.1 | 4.2 | 3.8 | 3.1 |
| iDB indexed, weak | 5.2 | 2.2 | 0.1 | 4.2 | 4.5 | 3 |
| ConcurrentDictionary | 0.3 | 0.5 | 0.1 | 0.4 | 0.2 | 2.3 |
| .NET MemoryCache | 0.4 | 0.6 | 0.1 | 0.5 | 0.3 | 2.4 |

**Batches.** Median µs per call with phase throughput in records per second.

| Store | Bulk insert | Bulk get | Bulk update | Insert objects/s | Get objects/s |
| --- | ---: | ---: | ---: | ---: | ---: |
| iDB Memory | 280.7 | 156.4 | 348.6 | 356,261 | 599,718 |
| iDB write-behind | 313.9 | 133.5 | 343.4 | 289,741 | 743,307 |
| iDB write-through | 4,465.3 | 134.7 | 4,491.9 | 23,686 | 641,573 |
| iDB SegmentCore | 4,011.5 | 682.1 | 3,859.9 | 27,894 | 166,907 |
| iDB Memory + events | 441.3 | 156.5 | 535.1 | 173,445 | 633,008 |
| iDB indexed, metadata | 603.9 | 157.1 | 423.3 | 160,128 | 631,397 |
| iDB indexed, strong | 606 | 278.2 | 434 | 159,028 | 298,313 |
| iDB indexed, weak | 608.1 | 282.3 | 429.6 | 157,016 | 340,217 |
| ConcurrentDictionary | 49.1 | 72.7 | 48.1 | 2,077,922 | 1,729,984 |
| .NET MemoryCache | 62.6 | 82.8 | 65.7 | 1,708,023 | 1,523,763 |

**Concurrent access.** p50 / p95 in µs with four workers and aggregate records per second.

| Store | Get p50 / p95 | 1 reader, objects/s | 4 readers, objects/s | 4 writers, objects/s | Insert p50 / p95 |
| --- | ---: | ---: | ---: | ---: | ---: |
| iDB Memory | 1.4 / 5.3 | 605,344 | 1,744,166 | 198,634 | 18.2 / 29.7 |
| iDB write-behind | 1.2 / 2.2 | 689,795 | 2,053,751 | 215,924 | 16.2 / 38.3 |
| iDB write-through | 1.4 / 2.3 | 669,544 | 2,142,259 | 292 | 12,718.7 / 16,510.7 |
| iDB SegmentCore | 7.4 / 18.5 | 159,591 | 424,562 | 611 | 5,988.1 / 10,183.2 |
| ConcurrentDictionary | 0.7 / 3.4 | 1,495,327 | 3,387,364 | 2,810,099 | 0.5 / 1 |
| .NET MemoryCache | 0.7 / 3.5 | 1,301,309 | 2,816,282 | 2,641,899 | 0.6 / 1.1 |

**Local indexed searches.** p50 / p95 in µs.

| Search | Matches | Calls | iDB indexed, metadata | iDB indexed, strong | iDB indexed, weak |
| --- | ---: | ---: | ---: | ---: | ---: |
| Exact ID | 1 | 64 | 2.9 / 3.4 | 2.9 / 3.5 | 2.9 / 5.6 |
| Numeric range | 200 | 20 | 271.5 / 284.5 | 281.4 / 321.1 | 279.5 / 347.4 |
| Prefix | 100 | 40 | 114.5 / 138.7 | 116.4 / 122.7 | 117.6 / 123.6 |
| Suffix | 100 | 40 | 114.1 / 117.8 | 118.1 / 131.2 | 117.9 / 123.8 |
| Team equality | 157 | 26 | 241.1 / 248.4 | 177.6 / 183.7 | 176 / 181.9 |

**Memory and restart.** Approximate managed retention and allocations. Native allocations are excluded.

| Store | Retained MiB | Allocated B / hit | Allocated B / miss | Reopen ms | Verified on disk |
| --- | ---: | ---: | ---: | ---: | ---: |
| iDB Memory | 7.63 | 925 | 0 | — | — |
| iDB write-behind | 17.07 | 925 | 0 | 130.05 | 9,872 |
| iDB write-through | 17.77 | 925 | 0 | 128.89 | 9,872 |
| iDB SegmentCore | 10.92 | 1,438 | 376 | 47.84 | 9,872 |
| iDB Memory + events | 9.4 | 925 | 0 | — | — |
| iDB indexed, metadata | 15.89 | 928 | 0 | — | — |
| iDB indexed, strong | 15.8 | 1,855 | 0 | — | — |
| iDB indexed, weak | 15.8 | 1,878 | 0 | — | — |
| ConcurrentDictionary | 2.5 | 482 | 0 | — | — |
| .NET MemoryCache | 3.48 | 482 | 0 | — | — |

**Local persistence.** Times in ms. Additional waiting covers the phase. Memory acceptance can precede disk confirmation.

| Store | 1 insert p50 | 512 replies | Extra wait | Bulk replies | Extra wait | Bulk through confirmation | Bulk objects/s confirmed |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB write-behind | 0.003 | 1.63 | 1,651.38 | 30.98 | 346.12 | 377.1 | 23,803 |
| iDB write-through | 3.125 | 1,691.56 | 0.01 | 378.95 | 0.01 | 378.96 | 23,686 |
| iDB SegmentCore | 3.071 | 1,625.75 | 0.01 | 321.79 | 0.01 | 321.8 | 27,893 |

</details>

<details>
<summary>Native InterfaceDB TCP, account checks and two devices</summary>

The actual TCP host used SegmentCore, TLS and an authenticated account. These timings are separate from the RESP2 comparison.

| InterfaceDB operation | Calls | Objects per call | p50, µs | p95, µs |
| --- | ---: | ---: | ---: | ---: |
| bulk-seed | 79 | up to 128 | 2,526.9 | 10,594.7 |
| physical-id | 24 | 1 | 258.2 | 1,926.7 |
| logical-key | 24 | 1 | 680.1 | 800 |
| search-exact | 16 | 1 | 379.7 | 1,372.5 |
| search-range | 16 | 200 | 1,186.1 | 5,564.2 |
| search-prefix | 16 | 100 | 677.8 | 1,001.3 |
| search-suffix | 16 | 100 | 901.4 | 9,420.6 |
| search-team | 16 | 157 | 1,081.9 | 1,295.8 |

**Account checks.** A signed setup and a trusted active account session can avoid repeated password callbacks. Authentication and authorization still apply. The 10,000-record setup took about 33 seconds to initialize a fresh client.

| InterfaceDB mode | Rows | Session | p50 / p95, µs | Password callbacks | Local checks | Logout denied |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Local-first | 128 | Active | 22.5 / 28.9 | 0 | 72 | Yes |
| Remote-first | 128 | Active | 11,719.7 / 12,281.1 | 0 | 120 | Yes |
| Local-first | 128 | Online validation | 202,214.1 / 204,894.7 | 72 | 0 | — |
| Remote-first | 128 | Online validation | 213,888.8 / 215,867 | 72 | 0 | — |
| Local-first | 10,000 | Active | 24 / 32 | 0 | 72 | Yes |
| Remote-first | 10,000 | Active | 11,742.6 / 12,272.5 | 0 | 120 | Yes |

**Earlier manual composition.** A different Memory setup with explicit refresh, before the final snapshot optimization. One timed refresh per mode.

| Manual iDB setup | Initial sync, s | Read p50 / p95, µs | One explicit refresh, ms |
| --- | ---: | ---: | ---: |
| LocalFirst | 32.25 | 108,008.8 / 137,395.8 | 211.76 |
| RemoteFirst | 33.12 | 132,166.5 / 156,596 | 173.24 |

**Two client instances.** A 128-record diagnostic with two clients in one process, TLS subscriptions and separate stores. The p50 / p95 timings are µs. A local hit got faster, while the time to see a change on the other client did not.

| Operation | Before p50 / p95 | After p50 / p95 | p50 change |
| --- | ---: | ---: | ---: |
| Local key hit | 332.7 / 6,142.1 | 11.8 / 91.9 | -96.5% |
| Local save | 3,604.9 / 3,724.7 | 3,262.2 / 13,599.9 | -9.5% |
| Edit visible on the other client | 40,174.9 / 50,332.7 | 41,034.5 / 65,891.7 | 2.1% |

</details>

<details>
<summary>Memory repository tuning · 768-record diagnostic</summary>

This development comparison combined several changes. It used three 128-record bulk calls and a delivery window up to 128. The first table uses µs. The second reports ms. The extra wait applies to the entire phase.

| Operation | Before p50 / p95 | After p50 / p95 | p50 change |
| --- | ---: | ---: | ---: |
| Memory insert | 3.2 / 6.6 | 2.8 / 6.8 | -12.5% |
| Memory hit | 1.3 / 2.2 | 1 / 1.4 | -23.1% |
| Memory miss | 0.3 / 0.4 | 0.1 / 0.2 | -66.7% |
| Memory update | 3.4 / 7.3 | 3 / 5.8 | -11.8% |
| Memory batch read | 216.7 / 246.8 | 149.1 / 155.7 | -31.2% |
| Memory insert, four writers | 18.3 / 47.6 | 19.5 / 33.4 | 6.6% |

| InterfaceDB delivery | Before p50, ms | After p50, ms | Before extra wait, ms | After extra wait, ms |
| --- | ---: | ---: | ---: | ---: |
| WriteThrough insert | 2.8342 | 3.0821 | 0.01 | 0.01 |
| WriteThrough bulk-insert | 417.5173 | 4.9702 | 0.01 | 0.01 |
| WriteThrough bulk-update | 419.5824 | 4.5088 | 0.01 | 0.01 |
| WriteBehind insert | 0.0033 | 0.0028 | 623.42 | 586.76 |
| WriteBehind bulk-insert | 0.3632 | 0.3984 | 1,304.45 | 12.08 |
| WriteBehind bulk-update | 0.3344 | 0.34 | 1,268.86 | 11.82 |

[More cache tuning measurements](memory-cache-tuning-20261223.md)

</details>
