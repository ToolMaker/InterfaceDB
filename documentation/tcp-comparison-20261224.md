# TCP, SQL and document database measurements · 24 December 2026

These measurements use the preview.23 source during development. They compare complete network calls for 10,000 objects. No in-process timings enter the tables. Use them to choose an experiment for your workload.

**What improved most** was saving many edits. A 1,200-record diagnostic reduced a 200-object save from 204 protocol commands to five. MessagePack went from 77.734 to 15.207 ms and Protobuf from 76.220 to 14.922 ms. That diagnostic preceded the final response-size checks. The 10,000-object run with the checks still used five commands. Requests can share a physical connection.

**Where time remains** is getting a complete object to the caller. Native SegmentCore with MessagePack and a saved index beat SQL Server bulk copy for 200 inserts and Dapper for ordinal suffix and contains. Dapper returned 948 range matches in 3.480 ms against 7.691 ms for that SegmentCore profile. For an edit followed by two searches the faster InterfaceDB save did not offset the following read costs.

## How to read the tables

- Latencies are milliseconds per call, median unless marked otherwise. Lower is faster. Throughput uses all 50 timed insert batches. A dash marks an operation that was not run.
- MP means MessagePack. PB means Protobuf. Both `memory` and `saved` use durable SegmentCore records with live in-memory indexes. Only `saved` writes a separate encrypted [index checkpoint](local-search-indexes.md).
- The four native InterfaceDB profiles used TLS, password login per physical connection, server search and metadata-only caching. The HTTPS profiles used a separate JSON gateway. Atlas and File were measured through that gateway. Do not infer the cost of a storage engine by subtracting different network paths.
- Each profile ran a 600-object check before one 10,000-object pass. There were 9,968 measured calls in the main sequence and 144 more for the edit comparison. One pass cannot establish a production latency guarantee.

## Reading complete objects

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

Prefix and suffix here use ordinal comparisons. The fixture had six application fields with indexes or the closest native equivalent. Different query engines chose different plans. Matching answers on this fixture do not establish identical text, collation or null semantics.

## Writing complete objects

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

## Saving edits and then searching

Eight measured waves followed one warm-up. Each edited 200 existing identities and changed range membership. Combined is the median of the elapsed time for the three calls in each wave. The table uses one transaction with a table-valued parameter for Dapper, a revision-checked batch for InterfaceDB and ordered conditional updates with journal acknowledgement for MongoDB. The last option does not guarantee an all-or-nothing multi-document commit. All six profiles passed a full-store comparison after every wave outside the timer.

| Provider | Save 200 | Next exact | Next range | Combined | Fastest wave | Slowest wave |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB SegmentCore · MP · saved | 12.535 | 4.338 | 4.641 | 21.389 | 20.061 | 38.361 |
| iDB SegmentCore · PB · saved | 13.832 | 4.767 | 5.871 | 25.469 | 21.669 | 36.111 |
| iDB SegmentCore · MP · memory | 12.614 | 3.099 | 4.106 | 20.098 | 18.652 | 24.447 |
| iDB SegmentCore · PB · memory | 12.603 | 4.234 | 4.149 | 21.527 | 19.753 | 34.971 |
| SQL Server · Dapper | 15.247 | 0.665 | 3.121 | 19.151 | 17.852 | 25.241 |
| MongoDB | 26.351 | 0.556 | 4.836 | 31.790 | 30.893 | 32.581 |

## Index costs at first use and after restart

The initial range query on the newly loaded MP database with checkpoints took 280.750 ms, including initial index work. Later 951-row queries had medians of 5.619 ms with a saved index and 5.581 ms in memory alone. The earlier 948-row population took 7.691 and 13.491 ms respectively. Neither comparison isolates a steady-state advantage from saving the index.

The restart experiment used a new host process with the same files after an orderly shutdown. The filesystem cache could still be warm. Each checkpoint profile recorded a miss, a save and a subsequent restore. The 30-second write-behind interval exceeded the client run. Each restart timing below is a single observation.

| Profile | Saved MiB | Host close | Store open | Index store open | First server query | Client to first result |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB SegmentCore · MP · saved | 1.11 | 45.57 | 231.75 | 36.62 | 201.70 | 788.49 |
| iDB SegmentCore · PB · saved | 1.11 | 47.67 | 206.09 | 39.03 | 241.99 | 920.42 |
| iDB SegmentCore · MP · memory | 0.00 | 5.46 | 217.83 | 0.39 | 324.83 | 908.50 |
| iDB SegmentCore · PB · memory | 0.00 | 4.70 | 223.76 | 0.38 | 297.28 | 939.02 |

The store-open intervals precede client creation. The last column includes login, the server query and a complete exact result. It already includes the preceding query interval. Budget for checkpoint space and shutdown work when deciding whether faster first use matters.

### Which indexes actually ran

On the restarted hosts, a separate probe recorded the property-index calls after the edit waves. The population differs from the earlier tables. The final two rows are the culture-sensitive string overloads. See [choosing an index](indexes.md) for semantics.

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

## Limits and regressions

The December 24 pre-change control used earlier working sources. It was not a comparison with the preview.22 package. In separate runs the new 200-insert median increased 8.9% for MP and 10.9% for PB. The PB contains median increased 25.3%. Process state and instrumentation differed. In longer read controls the largest observed increase was 3.7% for PB exact. These observations leave short-lived process costs and single writes worth measuring on your hardware.

### Reproduction conditions

- Separate client and server processes in an isolated Linux container network on Windows. Release .NET 10.0.12, four CPUs and 2,100 MiB per container, one active profile and one application caller at a time.
- Start the timer with application objects already constructed for writes. Include serialization or parameter binding, transport, execution and acknowledgement. Reads include full object materialization. Outside the timer, validate identity, content, age, name, role and application revision. Check InterfaceDB envelope identity, version and revision too.
- Each general profile performed 432 initial and 90 subsequent calls. These included 200 key hits, ten exact and ten range searches, five per other main read shape, 40 updates, 20 each of existence, delete, miss and single insert, 50 batches of 200 and first-use calls. Bulk copy participated only in the batch load and integrity checks.
- The native SegmentCore profiles used a shared partition, unencrypted record bodies over TLS, a 1,024-item page, mutation WAL and explicit log flushes. Batch mutation reads, commit cursors, inline reads, read-ahead and parallel decoding were enabled. The results do not estimate JWT verification, tenant-specific views or every security configuration.
- The gateway used HTTPS with Basic authentication. Gateway SegmentCore and Atlas used mutation logs with write-through and background maintenance disabled. File used durable publication. SQLite used WAL and FULL synchronous mode.
- SQL Server used encrypted TCP with a trusted test certificate and delayed durability disabled. PostgreSQL and MySQL used TLS with synchronous writes. MongoDB used one TLS node with journal acknowledgement. RavenDB used a client certificate and non-stale waits. CouchDB used HTTPS with ordinary bulk acknowledgements. Couchbase Server used authenticated private networking without TLS, default acknowledgements, up to 12 concurrent inserts and RequestPlus queries. Security and durability differ across providers.

See [TCP configuration](tcp-repository.md), [memory and distributed cache measurements](memory-cache-comparison-20261223.md) and [projected index reuse](tcp-projected-index-reuse.md) for related workloads.
