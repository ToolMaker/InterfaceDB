# InterfaceDB memory, TCP and cache delivery

23 December 2026 · .NET 10 Release · 10,000 typed objects · one measured run per configuration

**Use a local-first repository with an approved account session for a working set shared between devices.** Give each device its own durable local store. Use Memory with write-through when that store fits in RAM. Use write-behind for work that can be recovered if the process exits before the queue drains. A plain .NET cache used less memory for disposable key/value lookups in this test.

- **One warm key no longer decodes the whole local copy.** A counter went from five materialized objects to one for a five-row test. In a two-client diagnostic, the local read median went from 332.7 to 11.8 µs. The other client still took about 41 ms to see an edit. These were 128-row checks.
- **A batch can share one durable transaction.** On the 768-row comparison a 128-record write-through call went from 417.5 to 5.0 ms at the median with the new option enabled. Single durable saves showed no corresponding gain. Independent calls are never merged.
- **Authentication can cost more than storage.** Without a trusted current-account session, even a cache hit can require several online password checks. With the active session, the standard managed local-first repository returned a record in 24 µs at 10,000 records. Both read modes denied access on logout.
- **There is no general win over Redis.** On the same experimental cache protocol, Redis and Valkey led on single-key latency. InterfaceDB had better four-reader throughput than both and lower median latency than Redis in four of the five indexed searches. Prefix searches and bulk key operations lagged.

[Configuration and acknowledgement rules](memory-repository.md) · [Reproduction instructions](../StorageBenchmarks.Memory/README.md) · [Measurements CSV](measurements/memory-cache-20261223.csv)

## How to read the measurements

The in-process runs use Windows 10 build 19045, .NET 10.0.14 and SDK 10.0.403. Native TCP runs use the same Windows host. The comparison over a common TCP protocol runs separately inside Docker Desktop with Linux containers and a .NET 10.0.12 client. The benchmark clients use Release builds with tiered compilation disabled. The TCP runs use TLS and a disposable password. JWT was excluded from timing. Access and account-switch tests remain separate.

Unless a table specifies milliseconds, times are **microseconds per call**. P50 is the median, p95 the nearest-rank 95th percentile. Lower latency is better. Higher object throughput is better. A single trial cannot establish a stable percentage gain, especially on short batches, background synchronization and disk waits.

**Workload.** Each record has an ID, name, score, team, payload string and version. The main runs inserted 512 single records, 8,976 in 71 batches of up to 128 and 512 with four concurrent writers. They measured 1,024 hits per read phase, 1,024 misses, a full read in batches, 512 single updates, 8,976 batched updates and 128 deletes. The six fields of each returned object were checked against independent expected values, including the final 9,872 records. Empty responses, duplicates, lost updates and stale deletes fail the checks. Input construction happens before the timer. Encoding on saves and materialization on reads are inside it. Full result comparisons occur after the timer. Lightweight acknowledgement checks for identity, revision and status are included where applicable.

## What changed in the memory repository

**Matched comparison, 768 objects.** The first run used the prior working tree. The second used direct first-key reads, fewer per-save collections, deferred flush waiters and bounded delivery enabled at 128. There were 192 individual inserts, three 128-object bulk calls and 192 concurrent inserts. These timings compare the combined changes. They do not isolate each edit.

| Operation | Before p50 / p95 | After p50 / p95 | p50 change |
| --- | ---: | ---: | ---: |
| Memory insert | 3.2 / 6.6 | 2.8 / 6.8 | -12.5% |
| Memory hit | 1.3 / 2.2 | 1 / 1.4 | -23.1% |
| Memory miss | 0.3 / 0.4 | 0.1 / 0.2 | -66.7% |
| Memory update | 3.4 / 7.3 | 3 / 5.8 | -11.8% |
| Memory batch read | 216.7 / 246.8 | 149.1 / 155.7 | -31.2% |
| Memory insert, four writers | 18.3 / 47.6 | 19.5 / 33.4 | 6.6% |

A memory hit allocated about 1,306 B before and 922 B after. A miss went from 352 B to zero observed bytes. These are process counter differences per call. The reported miss times differ by only a few tenths of a microsecond. Four-writer insert latency grew slightly even though the single insert became faster.

| InterfaceDB delivery | Before p50, ms | After p50, ms | Before extra wait, ms | After extra wait, ms |
| --- | ---: | ---: | ---: | ---: |
| WriteThrough insert | 2.8342 | 3.0821 | 0.01 | 0.01 |
| WriteThrough bulk-insert | 417.5173 | 4.9702 | 0.01 | 0.01 |
| WriteThrough bulk-update | 419.5824 | 4.5088 | 0.01 | 0.01 |
| WriteBehind insert | 0.0033 | 0.0028 | 623.42 | 586.76 |
| WriteBehind bulk-insert | 0.3632 | 0.3984 | 1,304.45 | 12.08 |
| WriteBehind bulk-update | 0.3344 | 0.34 | 1,268.86 | 11.82 |

The extra wait is for the **entire phase** after all replies, not one call. Write-behind's median bulk acknowledgement actually rose from 0.363 to 0.398 ms. Its remaining wait for the 384-record insert phase fell from 1,304.45 to 12.08 ms. Write-through's single insert rose from 2.83 to 3.08 ms. The batch win comes from reducing durable commit boundaries inside one explicitly batched save.

**Compatibility.** `MaximumDeliveryBatchSize` defaults to 1. A value of 128 permits compatible SegmentCore and Atlas stores to apply a bounded window of conditional writes from one call. File stays on the individual path. Quiet imports, metadata-only updates and deletes stay separate. A conflict may reject an entire window. Prior committed windows stay committed. Confirm uncertain outcomes before retrying. No acknowledgement, conflict policy, account boundary or encryption default changes.

## In-process memory

These Windows controls serialize on write and deserialize on read so an edit to a returned object cannot mutate the stored copy. The dictionary and .NET MemoryCache controls do much less work on writes. They have no repository revisions, secondary index maintenance or backing transaction.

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

The first four columns in the batch table give identifiers and median latency per batch call. Rate columns use all objects divided by elapsed phase time. Local bulk reads loop over the requested keys in memory. The common TCP harness sends one multi-key command per batch. Both verify the returned order.

| Store | Get p50 / p95 | 1 reader, objects/s | 4 readers, objects/s | 4 writers, objects/s | Insert p50 / p95 |
| --- | ---: | ---: | ---: | ---: | ---: |
| iDB Memory | 1.4 / 5.3 | 605,344 | 1,744,166 | 198,634 | 18.2 / 29.7 |
| iDB write-behind | 1.2 / 2.2 | 689,795 | 2,053,751 | 215,924 | 16.2 / 38.3 |
| iDB write-through | 1.4 / 2.3 | 669,544 | 2,142,259 | 292 | 12,718.7 / 16,510.7 |
| iDB SegmentCore | 7.4 / 18.5 | 159,591 | 424,562 | 611 | 5,988.1 / 10,183.2 |
| ConcurrentDictionary | 0.7 / 3.4 | 1,495,327 | 3,387,364 | 2,810,099 | 0.5 / 1 |
| .NET MemoryCache | 0.7 / 3.5 | 1,301,309 | 2,816,282 | 2,641,899 | 0.6 / 1.1 |

The latency columns above use four workers. The rate columns count objects per second across the relevant workers. Memory reads scale better here than single-writer publication. The subscriber case delivered the expected 19,616 create, change and delete events excluding warm-up. Median single inserts took 8.2 µs with subscribers and 3.5 µs without.

### Local indexes

Each cell shows p50 / p95 in µs for a complete typed result. Plans were checked before timing. All result sets were checked again after version edits and deletions. The index contract covers case-sensitive ID and team, ordinal prefix and suffix, and numeric range.

| Search | Matches | Calls | iDB indexed, metadata | iDB indexed, strong | iDB indexed, weak |
| --- | ---: | ---: | ---: | ---: | ---: |
| Exact ID | 1 | 64 | 2.9 / 3.4 | 2.9 / 3.5 | 2.9 / 5.6 |
| Numeric range | 200 | 20 | 271.5 / 284.5 | 281.4 / 321.1 | 279.5 / 347.4 |
| Prefix | 100 | 40 | 114.5 / 138.7 | 116.4 / 122.7 | 117.6 / 123.6 |
| Suffix | 100 | 40 | 114.1 / 117.8 | 118.1 / 131.2 | 117.9 / 123.8 |
| Team equality | 157 | 26 | 241.1 / 248.4 | 177.6 / 183.7 | 176 / 181.9 |

On this workload the strong and weak object policies gave no consistent search advantage. Metadata-only had lower first-hit allocations. Every read still returns an isolated object.

### Memory and restart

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

Retained memory is the approximate managed heap change after inserts, before the measured read sweep. It can include fixtures, queues and backing state. It excludes native allocations. Reopen includes initialization of a fresh registration, with full verification afterwards. The resident copy increased restart time for this dataset. **Persisted secondary indexes were not implemented or tested.**

### Local confirmation times

All time columns in this table use **ms**. The first column of times is per call. Reply and wait times are whole phases. “Bulk” covers all 8,976 batched inserts.

| Store | 1 insert p50 | 512 replies | Extra wait | Bulk replies | Extra wait | Bulk through confirmation | Bulk objects/s confirmed |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB write-behind | 0.003 | 1.63 | 1,651.38 | 30.98 | 346.12 | 377.1 | 23,803 |
| iDB write-through | 3.125 | 1,691.56 | 0.01 | 378.95 | 0.01 | 378.96 | 23,686 |
| iDB SegmentCore | 3.071 | 1,625.75 | 0.01 | 321.79 | 0.01 | 321.8 | 27,893 |

Write-behind acknowledged the bulk phase with 8,464 records still pending. It took 377.1 ms to finish compared with 378.96 ms for write-through. Direct SegmentCore finished in 321.8 ms. The memory layer buys fast reads and early acknowledgement. Disk confirmation still costs real time. On 512 independent write-behind calls, 512 were pending at the first sample. The queue can fill when producers consistently outpace the backing store. Production limits stay unchanged.

## Native InterfaceDB TCP

The real `TcpStoreHost` uses durable SegmentCore, server-side indexed searches, a password account, connection login, discovery login and inline reads over TLS. The shared benchmark dataset uses one authorized account. The password provider and authentication are active. Direct point reads on the already logged-in connection made zero extra password callbacks in the timed series. Initial repository setup took 416.61 ms. Inserting 10,000 objects through 79 calls took 444.41 ms. This native Windows run is independent of the Linux RESP2 comparison.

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

For 16 measured searches p95 is the maximum. A physical record ID and a logical key have different lookup costs. The latter must respect logical groups. The prefix result here uses InterfaceDB's native protocol. It cannot be substituted into the Redis table.

## Account checks

The signed setup used subject-based server isolation, a ten-minute signed lease, the standard managed SegmentCore cache and independent client directories. For the 128-record control only the presence of a trusted current-account guard varied within each preference. Each row measures 24 warm reads. Counts cover only the measured interval.

| InterfaceDB mode | Rows | Session | p50 / p95, µs | Password callbacks | Local checks | Logout denied |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Local-first | 128 | Active | 22.5 / 28.9 | 0 | 72 | Yes |
| Remote-first | 128 | Active | 11,719.7 / 12,281.1 | 0 | 120 | Yes |
| Local-first | 128 | Online validation | 202,214.1 / 204,894.7 | 72 | 0 | — |
| Remote-first | 128 | Online validation | 213,888.8 / 215,867 | 72 | 0 | — |
| Local-first | 10,000 | Active | 24 / 32 | 0 | 72 | Yes |
| Remote-first | 10,000 | Active | 11,742.6 / 12,272.5 | 0 | 120 | Yes |

Both paths enforce access checks. With `IClientAccountSession` the client compares the current identity with the approved account and checks the signed lease. The initial login and remote operation checks remain mandatory. Clear the session on logout. A session must be owned by the application and reflect actual sign-in state. Offline revocation cannot be assumed to be immediate. Without a trusted guard, the approved setup requests online proof before using the cache. A connection login alone cannot authorize an offline read.

In the separate manual Memory → SegmentCore composition with explicit refresh and no signed guard, local-first and remote-first each made 24 credential callbacks for 24 timed reads. The local memory checks themselves took 2.1 and 1.9 µs respectively. The table below records that **earlier** configuration before the final snapshot optimization. Its explicit refresh uses a separate client to edit one record. It is a diagnostic of the original cost and includes only one refresh per mode.

| Manual iDB setup | Initial sync, s | Read p50 / p95, µs | One explicit refresh, ms |
| --- | ---: | ---: | ---: |
| LocalFirst | 32.25 | 108,008.8 / 137,395.8 | 211.76 |
| RemoteFirst | 33.12 | 132,166.5 / 156,596 | 173.24 |

At 10,000 records the signed setup took about 33 seconds to initialize each fresh client. The initial copy and ongoing hit cost must be budgeted separately. The signed comparison used a different local provider from manual composition. The matched 128-row control above isolates the account check.

### Index ownership

An index in the repository process inherits its authorized view. It needs no separate password and no JWT validation per key. Every application operation still requires authorization. A server can reuse an index for readers whose authorized partition and indexed values are identical. A password or service token cannot substitute for the end user's data scope. A separate index service remains a possible future design. See [index authorization](memory-repository.md#who-authenticates-an-index-lookup) and [projected index reuse](tcp-projected-index-reuse.md).

### Two local-first clients

Both clients used separate roots, real TLS subscriptions, the same authorized account and a benchmark-only provider with signed configuration composing Memory with write-through to a durable local SegmentCore store. These are two client instances in one process, without injected network delay. The server used a separate SegmentCore dataset. This diagnostic used 128 records, 24 key lookups, one warm edit and 12 timed edits.

| Operation | Before p50 / p95 | After p50 / p95 | p50 change |
| --- | ---: | ---: | ---: |
| Local key hit | 332.7 / 6,142.1 | 11.8 / 91.9 | -96.5% |
| Local save | 3,604.9 / 3,724.7 | 3,262.2 / 13,599.9 | -9.5% |
| Edit visible on the other client | 40,174.9 / 50,332.7 | 41,034.5 / 65,891.7 | 2.1% |

The visible interval starts when the first client begins the save and ends after the second observes a notification and checks the updated object. No manual refresh was used. All 12 edits arrived. Ending one session denied its next read and left the other usable. A separate test put another account's value under the same key, confirmed two-way delivery and verified isolation after deletion.

Previously, when the composition layer could not see a local mutation counter it rebuilt the directory of local keys for each read. A guarded Memory repository already has a committed snapshot ID. The wrapper now verifies that snapshot before using its directory. A stable hit uses a dictionary lookup and one materialization instead of decoding every row. A current, isolated single-match indexed expression can also use its candidates. Missing or untrusted snapshots require full validation. A local miss can still reach the remote, and arbitrary predicates and multi-match composition queries retain their previous semantics.

The reduction in rows read is deterministic. The magnitude of the timing gain is provisional. The 12-edit p95 values are maxima. Both the save and peer-visible p95 increased. Replication time did not improve. Account checks, tombstone filtering, revision checks and conflict handling still run.

## TCP comparison on a common cache protocol

These are **cache benchmarks with a test adapter**. A small RESP2 listener calls the real InterfaceDB memory repository. The native InterfaceDB service above requires a durable store. The adapter provides a common wire workload for comparison and must stay outside deployment. It omits the production transport's authorization, session and record-proof machinery.

The client used the same .NET code for InterfaceDB, Redis 8.12.2, Valkey 9.2.2 and Microsoft Garnet 2.2.15. Each server ran in a separate Linux container without a published port. A second container shared its loopback network. The test checked that an unauthenticated read failed, then established four reusable TLS connections with a generated password and a pinned certificate. Single-worker calls used one connection. Concurrent calls used one connection per worker. There was no pipelining. Setup is separate from operation timings.

### Volatile key and value operations

Clients serialized all six fields using MessagePack for each save and decoded each returned object. InterfaceDB also uses its repository on the server, including revision handling. The other three servers can keep the bytes directly. Each of these cases has a primary key only. No secondary search index was enabled for this table.

| Store | Insert | Get | Miss | Update | Delete | Get p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| InterfaceDB | 249.1 | 235.9 | 217.4 | 248.1 | 242.7 | 285.7 |
| Redis | 129 | 127.6 | 122.2 | 124.3 | 122.1 | 182.9 |
| Valkey | 124.4 | 126.2 | 120.4 | 124.3 | 121.8 | 181.2 |
| Garnet | 270.7 | 240.7 | 225.1 | 233.5 | 226 | 334 |

| Store | Bulk insert | Bulk get | Bulk update | Insert objects/s | Get objects/s |
| --- | ---: | ---: | ---: | ---: | ---: |
| InterfaceDB | 1,020.2 | 617.4 | 939 | 72,018 | 165,315 |
| Redis | 342.3 | 309.7 | 288.2 | 346,290 | 295,911 |
| Valkey | 322.1 | 321.3 | 291.9 | 365,411 | 290,260 |
| Garnet | 1,487.1 | 374.3 | 368 | 66,611 | 243,537 |

| Store | Get p50 / p95 | 1 reader, objects/s | 4 readers, objects/s | 4 writers, objects/s | Insert p50 / p95 |
| --- | ---: | ---: | ---: | ---: | ---: |
| InterfaceDB | 123.5 / 212.4 | 4,117 | 27,226 | 16,665 | 164.9 / 316 |
| Redis | 150.7 / 221.4 | 7,207 | 24,728 | 23,033 | 146.5 / 230.8 |
| Valkey | 148.7 / 206.5 | 7,305 | 25,060 | 23,372 | 150.2 / 217.3 |
| Garnet | 117.4 / 207.4 | 3,929 | 28,908 | 26,029 | 116.4 / 261 |

The fastest single-key hits were Valkey and Redis. With four readers InterfaceDB served 27,226 objects/s and Garnet led at 28,908. The result changed with concurrency. For bulk inserts InterfaceDB managed 72,018 objects/s against Redis at 346,290. The next profiling targets are the per-object work in the adapter and the cost of publishing a batch into the memory repository. Wire parsing, scheduling and storage cost have not been isolated.

### Indexed documents over TCP

Each entry is p50 / p95 in µs. Both sides used the same JSON input and decoded full results. Redis used JSON and Search, with case-sensitive tag indexes on ID, name and team, a suffix trie for name and a numeric score index. InterfaceDB used its declared property indexes. These results cover the fixture's ASCII values. Only these two configurations had equivalent search operations in the harness. Valkey and Garnet have no search results here.

| Search | Matches | Calls | InterfaceDB | Redis |
| --- | ---: | ---: | ---: | ---: |
| Exact ID | 1 | 64 | 265.1 / 335 | 341.2 / 739.8 |
| Numeric range | 200 | 20 | 1,235.7 / 1,851.1 | 1,387.6 / 2,450.8 |
| Prefix | 100 | 40 | 1,425 / 1,628 | 912 / 1,452.2 |
| Suffix | 100 | 40 | 725.6 / 834.8 | 923.9 / 1,094.1 |
| Team equality | 157 | 26 | 986.5 / 1,393.2 | 1,206.3 / 1,574.5 |

InterfaceDB had a lower median for four searches. Prefix took **1.425 ms** against **0.912 ms** for Redis. Prefix and suffix returned the same number of objects. Measure candidate traversal and materialization independently before attributing that difference to the index.

### Acknowledgement and persistence over TCP

The following two tables use **milliseconds** for times. The first timing column is the median insert. The remaining times cover 512 individual inserts or 8,976 batched inserts. Extra wait starts after the phase's final reply. Confirmed throughput includes that wait. Each server implements a different persistence contract.

- **InterfaceDB** drains changes into a durable SegmentCore store with a delivery window of up to 128 in one batch call. The fixture allows 12,000 pending mutations. It records the outstanding count, calls `FlushAsync` and verifies zero pending.
- **Redis and Valkey** use an append-only file with `everysec` or `always`. Each of the four connections waits for one local persistence acknowledgement. See [Redis persistence](https://redis.io/docs/latest/operate/oss_and_stack/management/persistence/), [Redis WAITAOF](https://redis.io/docs/latest/commands/waitaof/) and [Valkey WAITAOF](https://valkey.io/commands/waitaof/).
- **Garnet** uses a 1,000 ms commit interval and [COMMITAOF](https://microsoft.github.io/garnet/docs/commands/server#commitaof) for the asynchronous case. The synchronous case waits for the AOF commit in the reply.

#### Background persistence

| Store | 1 insert p50 | 512 replies | Extra wait | Bulk replies | Extra wait | Bulk through confirmation | Bulk objects/s confirmed |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| InterfaceDB | 0.266 | 144.85 | 2,961.22 | 78.07 | 518.58 | 596.65 | 15,044 |
| Redis | 0.135 | 83.43 | 910.78 | 28.87 | 971.08 | 999.95 | 8,976 |
| Valkey | 0.146 | 91.84 | 1.95 | 30.87 | 0.31 | 31.18 | 287,857 |
| Garnet | 0.251 | 135.89 | 8.06 | 69.16 | 2.37 | 71.54 | 125,474 |

InterfaceDB had 489 pending changes after the single inserts and 7,952 after the bulk phase. All reported pending counts drained. The single-save queue still needed about three seconds. Separate calls preserve their independent commit boundaries. A fast acknowledgement can leave a substantial recovery window.

#### Persistence in the reply

| Store | 1 insert p50 | 512 replies | Extra wait | Bulk replies | Extra wait | Bulk through confirmation | Bulk objects/s confirmed |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| InterfaceDB | 6.522 | 3,425.45 | 0.9 | 683.44 | 0.78 | 684.22 | 13,119 |
| Redis | 6.29 | 3,284.29 | 2.42 | 500.46 | 0.42 | 500.88 | 17,920 |
| Valkey | 6.203 | 3,222.58 | 2.09 | 470 | 0.26 | 470.27 | 19,087 |
| Garnet | 0.553 | 298.12 | 1.69 | 430 | 0.06 | 430.07 | 20,871 |

Individual synchronous inserts took about 6.2–6.5 ms on three providers. Garnet returned in 0.553 ms. AOF scheduling, filesystem layout and commit semantics vary across the containers. In the asynchronous case, Redis and Valkey reported very different waits even with the same configured AOF policy. A single observation cannot establish an equivalent power-loss guarantee or an engine ranking.

### Recovery checks

| Provider | After background persistence | After synchronous persistence |
| --- | ---: | ---: |
| InterfaceDB | 9,872 | 9,872 |
| Redis | 9,872 | 9,872 |
| Valkey | 9,872 | 9,872 |
| Garnet | 9,872 | 9,872 |

After the final confirmation each persistent server process was killed and restarted using its own data. The client verified the complete set of 9,872 objects, their contents, deleted keys and warm-up cleanup. This covers process restart **after confirmation**. A power cut or a crash with pending writes remains outside the test.

## Scope and follow-up

- Favor the existing account-aware local-first path for repeated reads when a local copy is acceptable. Include the initial synchronization cost, local disk space and the application's offline access policy in the decision.
- If the data is already available as a batch, measure `SaveManyAsync` with a bounded delivery window. Do not combine unrelated writes just to reach a benchmark figure. Confirm commit and retry behavior for the chosen store.
- Profile the slower single-key and prefix paths separately. Preserve isolated reads, ongoing authorization, ordered notifications, conditional revision checks and durable acknowledgement where selected.
- A future persistent index needs a way to prove which committed dataset, access partition and index definition it represents. A stale or unverifiable copy must be rebuilt or brought current before it can answer queries. Fast index startup remains a design proposal.

### Measurement provenance

The [raw measurement table](measurements/memory-cache-20261223.csv) includes the per-phase sample counts, the build identifier, the environment and restart results. The short build identifiers refer to the loaded InterfaceDB library. They do not identify the entire working tree.

- `7B3F7004BBDEE40A` was the original working-tree control at 768 rows.
- `544D6A0B76C21303` was the optimized 768-row comparison, the 10,000-row matrix, the account control and the first two-client run.
- `275D24DA948F16A5` includes the later guarded-read optimization. Its two-client diagnostic and the small 128-record verification exercise that change. The full matrix was run only once. The benchmark interface declaration was also simplified during native setup to avoid hiding inherited properties. The measured fields remained the same.

Focused tests covered memory delivery, Atlas, the two clients, account changes, indexed reads, denied operations and notification behavior. The package-release suites, production networks, third-party distributed cache invalidation, physical power loss and multi-machine capacity were outside this run.
