# Database and cache performance · 27 December 2026

[Changes since 25 December](#changes-since-25-december) · [Concurrent clients](#concurrent-clients) · [Database latency](#database-latency) · [Caches](#caches) · [Method](#method) · [CSV tables](measurements/2026-12-27/README.md)

**SegmentCore with MessagePack handled 875 updates/s with eight writers and 107 with one.** With 32 readers and 16 writers it handled 2,725 calls/s. In the same mixed test, SQL Server with Dapper handled 3,875 and PostgreSQL handled 7,983. For 200-record inserts, SegmentCore took 12.912 ms per batch compared with 46.581 ms for Dapper and 7.972 ms for PostgreSQL.

**What the numbers cover.** This report uses a development build measured on 27 December **before** the final TCP and storage changes for preview.24. The [release checks](preview24-validation.md) verified the packages separately. One pass per configuration used 10,000 records. The tables include 346,204 database calls and 110,100 cache commands. Each result applies to its own workload and access path.

## Changes since 25 December

### One client

The [25 December run](tcp-comparison-20261225.md) used the same input data and single-client request sequence. With SegmentCore, MessagePack and a saved index checkpoint, a 948-row range took **11.7% less time**, an update took **8.3% less** and a key hit took **24.0% more**. A later range after edits took 24.6% longer.

![SegmentCore over TCP with MessagePack. Median times fell for the 948-row range, updates, inserts, deletes and exact searches. Full reads, key hits and the later range took longer.](measurements/2026-12-27/latency.svg)

<details>
<summary>Read the chart as a table with sample counts and p95 latency</summary>

| Operation | Calls per run | 25 Dec · ms | 27 Dec · ms | Median time | 25 Dec p95 · ms | 27 Dec p95 · ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Range · 948 rows | 10 | 8.615 | 7.606 | 11.7% less | 22.214 | 21.317 |
| Update one | 40 | 9.685 | 8.880 | 8.3% less | 10.470 | 10.906 |
| Insert one | 20 | 10.218 | 9.443 | 7.6% less | 11.108 | 10.154 |
| Delete one | 20 | 9.272 | 8.592 | 7.3% less | 9.615 | 10.260 |
| Insert 200 | 50 | 13.557 | 12.912 | 4.8% less | 22.310 | 19.722 |
| Exact search | 10 | 0.945 | 0.908 | 3.9% less | 1.078 | 1.096 |
| Read all 10,000 | 5 | 61.964 | 64.130 | 3.5% more | 77.068 | 70.721 |
| Key lookup | 200 | 0.550 | 0.682 | 24.0% more | 0.656 | 1.011 |
| Later range · 951 rows | 30 | 5.442 | 6.779 | 24.6% more | 7.675 | 8.274 |

</details>

A key hit returns one object by key. These tests request each key individually. An exact search uses an indexed field. The 948-row measurement covers ten calls after the first range. The later range returns 951 records and pools 30 calls after edits. Insert 200 measures one batch. Percentage changes use the unrounded median from each run.

### Other InterfaceDB configurations

The two native profiles use TCP over TLS. MP means MessagePack and PB means Protobuf. The HTTPS rows include a separate JSON gateway. Compare gateway results with each other when choosing among Atlas, File and SegmentCore behind that gateway.

| Provider and route | Operation | 25 Dec · ms | 27 Dec · ms | Median time |
| --- | --- | ---: | ---: | ---: |
| SegmentCore PB | Later range · 951 rows | 7.057 | 5.784 | 18.0% less |
| SegmentCore PB | Range · 948 rows | 7.592 | 9.592 | 26.3% more |
| SegmentCore HTTPS | Read all 10,000 | 82.274 | 70.080 | 14.8% less |
| SegmentCore HTTPS | Range · 948 rows | 9.465 | 9.440 | 0.3% less |
| Atlas HTTPS | Key lookup | 0.518 | 0.461 | 11.0% less |
| Atlas HTTPS | Update one | 7.227 | 6.669 | 7.7% less |
| Atlas HTTPS | Read all 10,000 | 74.773 | 88.419 | 18.2% more |
| File HTTPS | Filter · 3,251 rows | 35.827 | 23.869 | 33.4% less |
| File HTTPS | Read all 10,000 | 137.121 | 128.894 | 6.0% less |
| File HTTPS | Exact search | 0.579 | 1.747 | 201.5% more |

The table selects examples from both directions. The [complete single-client comparison](measurements/2026-12-27/single-client.csv) includes all 443 operation and configuration pairs, with sample counts, median times and 95th percentiles. Native host settings also changed between dates. A single pass cannot tell how much of a difference came from one code change.

### Concurrent runs on both dates

| Workload | 25 Dec calls | 27 Dec calls | 25 Dec calls/s | 27 Dec calls/s |
| --- | ---: | ---: | ---: | ---: |
| Key · 1 reader | 320 | 2,048 | 1,700 | 1,891 |
| Key · 8 readers | 768 | 8,192 | 7,809 | 17,346 |
| Range · 1 reader | 48 | 128 | 230 | 226 |
| Range · 8 readers | 128 | 384 | 574 | 574 |
| Update · 1 writer | 48 | 192 | 103 | 107 |
| Update · 8 writers | 192 | 384 | 101 | 875 |
| 8 readers + 4 writers | 608 | 1,216 | 516 | 1,402 |
| 16 readers + 8 writers | 1,216 | 2,432 | 538 | 2,424 |
| 32 readers + 16 writers | 2,432 | 4,864 | 518 | 2,725 |

These are SegmentCore MessagePack rates. **The number of calls changed.** The 48-client test doubled from 2,432 to 4,864 calls. On 27 December the host could group concurrent writes. The eight-reader range rate rounded to 574 calls/s on both dates. The two runs show what each setup achieved. For a controlled speedup measurement, keep the workload length and host settings fixed.

<details>
<summary>Compare both native serializers in calls per second</summary>

| Requests per second | 25 Dec · MP | 27 Dec · MP | 25 Dec · PB | 27 Dec · PB |
| --- | ---: | ---: | ---: | ---: |
| Key · 1 reader | 1,700 | 1,891 | 1,842 | 1,818 |
| Key · 8 readers | 7,809 | 17,346 | 7,259 | 18,935 |
| Range · 1 reader | 230 | 226 | 211 | 243 |
| Range · 8 readers | 574 | 574 | 568 | 636 |
| Update · 1 writer | 103 | 107 | 99 | 107 |
| Update · 8 writers | 101 | 875 | 98 | 829 |
| 8 readers + 4 writers | 516 | 1,402 | 524 | 1,495 |
| 16 readers + 8 writers | 538 | 2,424 | 535 | 2,803 |
| 32 readers + 16 writers | 518 | 2,725 | 540 | 3,121 |

</details>

[25 December concurrent data](measurements/2026-12-27/concurrency-25-dec.csv) · [27 December concurrent data](measurements/2026-12-27/concurrency.csv)

## Concurrent clients

### How the writers shared commits

The host recorded the following transaction events for native SegmentCore with MessagePack. The client used independent authenticated connections. Each writer updated separate records. No reader was active in these two tests.

| Writers | Updates | Transactions | Updates per transaction | Mean transaction · ms | Updates/s | Update p95 · ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1W | 192 | 192 | 1.0 | 6.70 | 107 | 10.23 |
| 8W | 384 | 48 | 8.0 | 6.59 | 875 | 11.32 |

With eight writers, the host committed eight updates per transaction on average. For comparison, a single writer committed one update at a time. A transaction still took about 6.6 ms. Grouping let more callers share that work. The update p95 includes the full client round trip. The mean transaction time measures work inside it. [Transaction counts and timings](measurements/2026-12-27/transactions.csv)

### Throughput across databases

Higher is better. Each value is **completed calls per second** over the full test interval. Each column uses a separate workload. R means readers and W means writers. The 8R-range workload retrieves 948 complete objects per call. A mixed call can be a key read, range or update.

| Configuration | 1R | 8R | 8R-range | 1W | 8W | 32R16W |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| SegmentCore MP | 1,891 | 17,346 | 574 | 107 | 875 | 2,725 |
| SegmentCore PB | 1,818 | 18,935 | 636 | 107 | 829 | 3,121 |
| SegmentCore HTTPS | 2,023 | 20,589 | 465 | 127 | 359 | 2,686 |
| Atlas HTTPS | 1,942 | 19,637 | 873 | 131 | 339 | 3,140 |
| File HTTPS | 2,135 | 25,110 | 173 | 52 | 120 | 724 |
| PostgreSQL | 2,733 | 21,993 | 2,037 | 271 | 1,176 | 7,983 |
| SQL Server ADO.NET | 2,296 | 14,120 | 1,775 | 127 | 439 | 3,093 |
| SQL Server Dapper | 2,197 | 14,049 | 1,800 | 128 | 338 | 3,875 |
| MySQL | 3,750 | 29,972 | 1,277 | 70 | 252 | 2,486 |
| SQLite HTTPS | 2,003 | 15,145 | 1,402 | 135 | 114 | 447 |
| SQLite Dapper HTTPS | 1,968 | 16,748 | 1,162 | 138 | 99 | 432 |
| MongoDB | 2,277 | 14,345 | 1,096 | 223 | 938 | 6,132 |
| RavenDB | 1,801 | 11,627 | 305 | 67 | 379 | 3,258 |
| Couchbase Server | 3,442 | 20,984 | 46 | 2,876 | 15,615 | 453 |
| CouchDB | 751 | 3,400 | 11 | 54 | 184 | 101 |
| LiteDB HTTPS | 1,814 | 11,998 | 637 | 897 | 1,560 | 3,541 |
| Couchbase Lite HTTPS | 1,951 | 15,263 | 189 | 1,009 | 1,544 | 1,676 |

SQL Server bulk copy only ran batch inserts. In the 48-client mix each reader made 112 key lookups and 16 range requests. Each writer issued 48 conditional updates. The total was 3,584 key lookups, 512 ranges and 768 updates. Everyone started together and the slowest client determined the finish time. These fixed workloads measure completed work over a finite interval.

<details>
<summary>Smaller mixed workloads and the single-reader range · calls per second</summary>

| Configuration | 1R-range | 8R4W | 16R8W | 32R16W |
| --- | ---: | ---: | ---: | ---: |
| SegmentCore MP | 226 | 1,402 | 2,424 | 2,725 |
| SegmentCore PB | 243 | 1,495 | 2,803 | 3,121 |
| SegmentCore HTTPS | 120 | 1,437 | 2,204 | 2,686 |
| Atlas HTTPS | 140 | 1,481 | 2,049 | 3,140 |
| File HTTPS | 121 | 665 | 686 | 724 |
| PostgreSQL | 411 | 3,743 | 4,300 | 7,983 |
| SQL Server ADO.NET | 399 | 1,106 | 2,106 | 3,093 |
| SQL Server Dapper | 439 | 2,578 | 3,677 | 3,875 |
| MySQL | 436 | 895 | 1,580 | 2,486 |
| SQLite HTTPS | 207 | 675 | 504 | 447 |
| SQLite Dapper HTTPS | 229 | 650 | 515 | 432 |
| MongoDB | 195 | 3,267 | 4,949 | 6,132 |
| RavenDB | 68 | 861 | 1,573 | 3,258 |
| Couchbase Server | 32 | 396 | 438 | 453 |
| CouchDB | 4 | 99 | 104 | 101 |
| LiteDB HTTPS | 191 | 3,612 | 3,892 | 3,541 |
| Couchbase Lite HTTPS | 134 | 1,995 | 1,807 | 1,676 |

</details>

### What a caller waited for

In the 48-client test, 95% of SegmentCore MP updates completed in **75.59 ms** or less, compared with **45.03 ms** for SQL Server with Dapper. An overall rate can hide a slow operation.

| Configuration | Key · ms | 948 rows · ms | Update · ms | All calls · ms |
| --- | ---: | ---: | ---: | ---: |
| SegmentCore MP | 28.76 | 79.97 | 75.59 | 56.55 |
| SegmentCore PB | 20.56 | 70.16 | 60.62 | 45.03 |
| SegmentCore HTTPS | 16.50 | 103.65 | 60.50 | 71.54 |
| Atlas HTTPS | 22.79 | 94.24 | 52.76 | 48.18 |
| File HTTPS | 65.45 | 543.47 | 170.20 | 348.11 |
| PostgreSQL | 7.92 | 15.29 | 50.52 | 14.83 |
| SQL Server ADO.NET | 6.77 | 250.68 | 35.08 | 61.06 |
| SQL Server Dapper | 10.97 | 64.12 | 45.03 | 44.87 |
| MySQL | 11.50 | 77.89 | 93.04 | 52.33 |
| SQLite HTTPS | 98.29 | 824.50 | 1,020.81 | 513.18 |
| SQLite Dapper HTTPS | 85.90 | 924.57 | 1,184.34 | 408.57 |
| MongoDB | 12.69 | 30.32 | 29.12 | 23.23 |
| RavenDB | 9.67 | 113.10 | 75.58 | 81.72 |
| Couchbase Server | 22.07 | 790.19 | 3.25 | 641.31 |
| CouchDB | 44.32 | 3,267.34 | 302.27 | 2,879.20 |
| LiteDB HTTPS | 22.30 | 80.04 | 44.83 | 43.93 |
| Couchbase Lite HTTPS | 50.47 | 156.27 | 79.00 | 86.95 |

All four columns show p95 in milliseconds. Lower is better. An operation contributes one sample even when it returns hundreds of objects.

### Reads during writes

In mixed workloads, every fourth read targeted a record scheduled for an update. The client checked 30,464 such reads against the expected complete versions. Of those, 8,977 ended before the write started and saw the previous value. Another 19,432 started after acknowledgement and saw the replacement. Of the 2,055 that overlapped the corresponding write, 1,389 saw the previous version and 666 saw the newer one.

Each writer updated its own keys outside the range filter. Same-key write contention and changing range membership remain separate tests. [Read visibility counts](measurements/2026-12-27/read-visibility.csv)

## Database latency

Median **milliseconds per call**, with one client. Lower is better. Timing covers client serialization or parameter binding, transport, server processing and construction of the returned objects. For writes, the application prepared the objects and any existing revision handles before starting the timer. A dash means the operation was outside that configuration.

### Reads

| Configuration | Key | Exact search | 948 rows | All 10,000 | Suffix · 20 |
| --- | ---: | ---: | ---: | ---: | ---: |
| SegmentCore MP | 0.682 | 0.908 | 7.606 | 64.130 | 1.312 |
| SegmentCore PB | 0.543 | 0.907 | 9.592 | 60.020 | 1.267 |
| SegmentCore HTTPS | 0.442 | 0.515 | 9.440 | 70.080 | 0.885 |
| Atlas HTTPS | 0.461 | 0.544 | 8.342 | 88.419 | 0.943 |
| File HTTPS | 0.582 | 1.747 | 15.774 | 128.894 | 0.777 |
| PostgreSQL | 0.325 | 0.338 | 2.629 | 17.117 | 1.467 |
| SQL Server ADO.NET | 0.405 | 0.436 | 3.745 | 30.352 | 2.963 |
| SQL Server Dapper | 0.413 | 0.424 | 3.114 | 27.176 | 3.181 |
| MySQL | 0.256 | 0.275 | 2.559 | 17.023 | 3.417 |
| SQLite HTTPS | 0.485 | 0.531 | 6.920 | 64.938 | 1.630 |
| SQLite Dapper HTTPS | 0.426 | 0.468 | 6.765 | 47.831 | 1.570 |
| MongoDB | 0.405 | 0.455 | 7.221 | 50.544 | 5.068 |
| RavenDB | 0.513 | 0.571 | 17.715 | 76.887 | 7.957 |
| Couchbase Server | 0.258 | 0.290 | 25.241 | 214.423 | 26.076 |
| CouchDB | 1.288 | 1.380 | 256.029 | 1,407.564 | 2,564.030 |
| LiteDB HTTPS | 0.535 | 0.609 | 9.997 | 73.149 | 12.387 |
| Couchbase Lite HTTPS | 0.495 | 0.560 | 12.823 | 113.140 | 3.567 |

The suffix search uses ordinal string semantics in InterfaceDB. Key and exact lookup each return one record. The “All 10,000” column measures the time to return the complete dataset in one operation.

### Writes

| Configuration | Insert one | Update one | Delete one | Insert 200 |
| --- | ---: | ---: | ---: | ---: |
| SegmentCore MP | 9.443 | 8.880 | 8.592 | 12.912 |
| SegmentCore PB | 9.396 | 9.833 | 8.841 | 13.535 |
| SegmentCore HTTPS | 6.864 | 6.783 | 6.782 | 30.831 |
| Atlas HTTPS | 6.555 | 6.669 | 6.582 | 13.340 |
| File HTTPS | 16.681 | 17.564 | 10.961 | 1,373.130 |
| PostgreSQL | 3.277 | 3.284 | 3.273 | 7.972 |
| SQL Server ADO.NET | 7.573 | 6.904 | 6.858 | 71.346 |
| SQL Server Dapper | 6.673 | 6.708 | 7.225 | 46.581 |
| MySQL | 9.812 | 12.618 | 12.302 | 20.232 |
| SQLite HTTPS | 6.896 | 7.264 | 6.639 | 14.826 |
| SQLite Dapper HTTPS | 6.820 | 6.858 | 6.700 | 43.369 |
| MongoDB | 3.496 | 3.743 | 3.631 | 10.322 |
| RavenDB | 12.684 | 12.434 | 12.610 | 21.331 |
| Couchbase Server | 0.300 | 0.285 | 0.301 | 10.290 |
| CouchDB | 17.206 | 17.067 | 17.733 | 40.144 |
| LiteDB HTTPS | 0.653 | 0.853 | 0.670 | 33.079 |
| Couchbase Lite HTTPS | 0.640 | 0.572 | 0.560 | 11.843 |
| SQL Server bulk copy | — | — | — | 22.766 |

Inserting 200 objects took **12.912 ms** with SegmentCore MP, **46.581 ms** with Dapper and **22.766 ms** with SQL Server bulk copy. PostgreSQL took **7.972 ms**. For one update, Dapper finished sooner than SegmentCore MP. Batch atomicity, acknowledgement rules and access paths differ by provider.

### Startup and first use

| Configuration | Open + first read · ms | First range · ms | Next 10 ranges · ms |
| --- | ---: | ---: | ---: |
| SegmentCore MP | 272.28 | 281.873 | 7.606 |
| SegmentCore PB | 275.87 | 309.069 | 9.592 |
| SegmentCore HTTPS | 5.08 | 35.265 | 9.440 |
| Atlas HTTPS | 4.66 | 34.628 | 8.342 |
| File HTTPS | 4.95 | 29.344 | 15.774 |
| PostgreSQL | 11.06 | 3.460 | 2.629 |
| SQL Server Dapper | 8.52 | 17.382 | 3.114 |
| MongoDB | 19.75 | 8.731 | 7.221 |

The first column measures the median time to open and perform a first read when setting up concurrent clients. The last two come from the separate single-client test. The first range includes any index initialization triggered by the call. The last column is the median of the next ten calls. [Connection and reopen timings](measurements/2026-12-27/startup.csv)

## Caches

These tests used a separate authenticated TLS workload. A test-only RESP2 adapter exposed InterfaceDB Memory. It bypasses the native TCP repository protocol. Its measurements apply to the cache harness. Redis 8.12.2, Valkey 9.2.2 and Microsoft Garnet 2.2.15 used their own servers. A single get returns one record. The four-client columns show separate runs with four readers or four writers.

### Memory only

| Memory only | One get · µs | 4 readers · records/s | 4 writers · records/s |
| --- | ---: | ---: | ---: |
| InterfaceDB Memory | 245.4 | 28,832 | 16,304 |
| Redis | 132.2 | 23,032 | 24,155 |
| Valkey | 130.3 | 22,586 | 21,698 |
| Garnet | 245.7 | 28,179 | 27,208 |

One get shows median microseconds for one client, where lower is better. Throughput is in records per second, where higher is better. InterfaceDB Memory delivered the highest four-reader rate here. Redis and Valkey had lower single-get latency. All four lost their volatile records on process restart as expected.

### Backed caches

| Cache | Mode | 4 readers · records/s | Writes acknowledged/s | Writes completed/s | Final wait · ms |
| --- | --- | ---: | ---: | ---: | ---: |
| Memory + SegmentCore | Write-through | 26,643 | 149 | 149 | 0.83 |
| Redis | Write-through | 23,884 | 309 | 309 | 0.28 |
| Valkey | Write-through | 24,500 | 322 | 322 | 0.47 |
| Garnet | Write-through | 28,368 | 1,980 | 1,980 | 0.03 |
| Memory + SegmentCore | Write-behind | 26,636 | 17,697 | 160 | 3,180.86 |
| Redis | Write-behind | 25,147 | 20,909 | 510 | 978.91 |
| Valkey | Write-behind | 23,837 | 22,069 | 21,801 | 0.28 |
| Garnet | Write-behind | 29,672 | 24,139 | 23,287 | 0.78 |

For 512 individual inserts across four writers, the acknowledged rate stops at the last reply. The completed rate includes the final persistence check. For example, InterfaceDB write-behind acknowledged all 512 in **28.93 ms**. With 508 changes pending, the completion step took another **3,180.86 ms**. That changes the measured rate from 17,697 to about 160 records/s.

The completion checks use different mechanisms. InterfaceDB write-through waits for the backing store on each write. Write-behind accepts records into memory and drains the queue with `FlushAsync`. Redis and Valkey use append-only persistence with `always` or `everysec` and a local `WAITAOF` check on all connections. Garnet uses commit-wait or a 1,000 ms interval with `COMMITAOF`. A periodic flush can fall just before or after the last reply. One short run cannot establish sustained write throughput.

### Indexed cache searches

Medians in **microseconds per search**. The count in each heading gives the number of returned objects. InterfaceDB used its property indexes and Redis used JSON with Search. The scalar setting copies decoded scalar objects. The standard InterfaceDB setting retains metadata and decodes on demand.

| Cache | Exact · 1 | Range · 200 | Prefix · 100 | Suffix · 100 | Team · 157 |
| --- | ---: | ---: | ---: | ---: | ---: |
| InterfaceDB Memory | 274.2 | 1,297.0 | 757.6 | 746.4 | 1,028.1 |
| InterfaceDB Memory (scalar) | 283.2 | 1,292.9 | 724.0 | 705.8 | 942.0 |
| Redis | 318.0 | 1,317.7 | 841.3 | 871.5 | 1,009.6 |

<details>
<summary>All 18 cache configurations, including repeat reads and bulk calls</summary>

| Cache | Mode | Repeat get · µs | Get p95 · µs | 4 readers · records/s | Bulk get · records/s | Bulk insert · completed/s |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| InterfaceDB Memory | Memory only | 245.4 | 283.2 | 28,832 | 167,380 | — |
| Redis | Memory only | 148.1 | 276.4 | 23,032 | 286,363 | — |
| Valkey | Memory only | 143.3 | 242.8 | 22,586 | 287,709 | — |
| Garnet | Memory only | 238.9 | 285.8 | 28,179 | 256,506 | — |
| Memory + SegmentCore | Write-through | 244.2 | 287.6 | 26,643 | 155,437 | 11,508 |
| Redis | Write-through | 127.7 | 164.0 | 23,884 | 294,067 | 17,649 |
| Valkey | Write-through | 127.7 | 173.7 | 24,500 | 264,226 | 18,871 |
| Garnet | Write-through | 219.2 | 267.0 | 28,368 | 253,582 | 19,099 |
| Memory + SegmentCore | Write-behind | 241.2 | 279.7 | 26,636 | 164,786 | 14,896 |
| Redis | Write-behind | 157.2 | 229.1 | 25,147 | 288,308 | 8,943 |
| Valkey | Write-behind | 147.1 | 257.7 | 23,837 | 288,972 | 312,603 |
| Garnet | Write-behind | 222.6 | 278.9 | 29,672 | 260,121 | 134,509 |
| InterfaceDB Memory | Indexed | 255.8 | 310.3 | 27,727 | 131,329 | — |
| Redis | Indexed | 142.4 | 210.6 | 21,542 | 141,370 | — |
| InterfaceDB Memory (scalar) | Memory only | 243.7 | 294.5 | 25,506 | 130,596 | — |
| Memory + SegmentCore (scalar) | Write-through | 244.0 | 288.1 | 25,320 | 136,304 | 13,402 |
| Memory + SegmentCore (scalar) | Write-behind | 238.0 | 287.4 | 27,411 | 141,080 | 15,025 |
| InterfaceDB Memory (scalar) | Indexed | 274.0 | 380.1 | 27,259 | 111,099 | — |

Bulk operations sent up to 128 objects per command. P95 refers to the repeat get. The last column counts objects per second through the persistence check. Volatile configurations have no persistence check.

</details>

All ten persistent configurations recovered the expected 9,872 remaining records after the final wait and process restart. The eight volatile configurations restarted empty. See [per-operation cache data](measurements/2026-12-27/cache.csv) and [restart results](measurements/2026-12-27/cache-restart.csv).

## Method

- **Environment.** One Windows workstation with a Ryzen 9 3950X, 16 cores and 32 logical processors. Docker Desktop with WSL2 ran separate Linux containers for the client and server. Each had a four-CPU limit and 2,100 MiB of memory. They shared physical cores. Database traffic crossed a private bridge. Cache traffic used a shared loopback network namespace. No WAN delay was added.
- **Order and sample size.** The full passes in these tables ran between 00:50 and 01:47 South African Standard Time (UTC+2). The harness checked host activity before each run. A 600-row database check or 128-key cache check preceded one timed pass with 10,000 records. An early RavenDB restart needed a readiness check and Couchbase needed a bounded wait for an index setup error. The affected checks were repeated. No completed full run was repeated. These are development measurements on one machine. Changes in scheduling, warm-up, storage, host settings and test order can affect results. Small differences need another run.
- **Database work.** The same six-field objects, order and expected values were checked across providers. Setup and extra validation reads are outside the reported call totals. Single-call timers stop before result verification. Concurrent rates include verification in the elapsed time. Database medians average the central pair when needed. Database p95 and both cache percentiles use nearest rank. With few samples p95 may be the slowest call.
- **Native InterfaceDB.** Both serializers used the same TCP transport with TLS, one password login per pinned connection, a shared data scope, metadata caching, server search, 1,024-item pages and a saved index checkpoint. Native SegmentCore used explicit log flushes. The 27 December host allowed up to 16 updates per group and one second of admission waiting. The earlier single-client host used zero wait. The concurrent profile on 25 December used bounded decoding and one-second waits. Protobuf here used InterfaceDB TCP. No gRPC endpoint, JWT, per-tenant policy or subscriber workload was timed.
- **HTTPS gateways.** The JSON gateway used Basic authentication, a shared repository and separate edit handles. Atlas and SegmentCore used write-through mutation logs with background maintenance disabled. File used durable publication. SQLite used WAL and synchronous FULL. The gateway and native profiles differ in both transport and persistence.
- **SQL.** SQL Server 2022 Developer used Microsoft.Data.SqlClient with encrypted SQL login, a trusted lab certificate, pooling off and delayed durability off. The direct, Dapper and bulk-copy routes are separate. PostgreSQL 17.5 used Npgsql over TLS with synchronous commit and fsync. MySQL used TLS and InnoDB flush mode 1.
- **Document databases.** MongoDB used TLS, SCRAM and single-node journal acknowledgement. RavenDB used HTTPS with a client certificate and waited for non-stale results. CouchDB used HTTPS, revision checks and ordinary bulk acknowledgements. Couchbase Server used authenticated, isolated TCP without TLS, default acknowledgements, CAS updates and RequestPlus queries. LiteDB and Couchbase Lite ran behind HTTPS gateways.
- **Restart.** Single-client tests reopened and checked every row. Concurrent tests restarted the database process after 1,920 edits per configuration and verified all 10,000 records. Cache restart followed the completion check. The tests do not cover physical power loss, replication, mobile devices or failover.

### Reading the evidence

The public tables cover 18 database configurations with one client, 17 with concurrent clients and 18 cache configurations. The totals include 8,924 single-client calls, 337,280 concurrent calls and 110,100 cache commands. They exclude warm-up, smoke checks, setup, extra integrity reads and older dates. The 25 December reference uses the saved-checkpoint native profiles for single-client timing and the bounded native profiles for concurrency.

The development snapshot included local changes. The release tag points to a later build. Use the [measurement files](measurements/2026-12-27/README.md) to check the published figures, the [earlier study](tcp-comparison-20261225.md) for its own settings and the [release notes](preview24-release-notes.md) for the software that shipped. The later [ordered ID batch API](record-batches-and-tcp-tracing.md) and protocol changes require fresh measurements.

[Project overview](../README.md) · [Performance archive](performance-archive.md) · [Benchmark controls](production-benchmark-gate.md)
