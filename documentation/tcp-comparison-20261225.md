# InterfaceDB performance under concurrent load · 25 December 2026

**Keep the existing bounded read scheduling as the default.** The adaptive strategy improved some runs and made others slower. The clearest improvement was keeping authenticated clients connected through short bursts of contention. The 600-record workload exhausted its login budget in all three trials at 100 ms. At 250 ms both waits let it complete in all three trials with the existing authentication limits and write guarantees. The 10,000-record runs used 1,000 ms for each wait.

**The next performance priority is shared-scope admission.** With eight readers, native MessagePack went from 1,700 to 7,809 key reads per second. With eight writers it went from 103 to 101 updates per second. All the writers needed the same exclusive data scope. Most of the additional time passed before the host admitted their commands.

At 32 readers and 16 writers, MessagePack completed 518 calls/s. SQL Server through Dapper completed 4,725 calls/s, or 9.1 times as many. The respective update p95s were 234.0 and 38.4 ms. The current TCP path does not scale like SQL Server for this workload.

**Scope of the result.** One network run per profile with 10,000 records, 22 single-client profiles and nine concurrent profiles. All 63,044 timed calls passed validation. This count includes 8,208 concurrent updates. It excludes smaller experiments, warm-up, setup and verification calls. MP means MessagePack and PB means Protobuf. Times are milliseconds. A dash marks an operation outside a profile's scope.

See [read execution policy](read-execution-policy.md), [TCP admission](tcp-transport.md#short-waits-for-a-busy-scope) and the [previous comparison](tcp-comparison-20261224.md). These results use development sources. They do not describe an installed NuGet version.

## What changed in InterfaceDB

1. **Read workers.** A contract can supply an application-owned strategy to limit eligible decoding and text filtering. The built-in adaptive strategy uses available workers and a GC memory signal. It shares a process-wide budget for extra workers. No caller waits for that budget. The default stays on the existing size-aware path. An explicitly configured parallel TCP index build now respects the contract read ceiling too.
2. **TCP admission.** The new optional wait applies to an authenticated client renewing an ordinary repository lease before it sends a command. The existing inline-read wait has its own setting. Both default to zero. A host rechecks identity, session, authorization and scope after waiting. This does not pool sessions, replay a dispatched mutation or grant simultaneous write ownership.
3. **Preserved behavior.** Storage layout, ordering, conflict checks, durability defaults, record visibility and serialization remain in place. The synchronous decoding prototype was discarded. Other databases kept their own planning and locking strategies.

## Concurrent calls per second

Higher is better. A column describes one workload. R means readers and W means writers. Key and range columns use only readers. The range returns 948 full objects. The three mixed workloads use identical proportions.

| Profile | 1 key | 8 key | 1 range | 8 range | 1 writer | 8 writers | 8R+4W | 16R+8W | 32R+16W |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB MP bounded | 1,700 | 7,809 | 230 | 574 | 103 | 101 | 516 | 538 | 518 |
| iDB MP adaptive | 1,739 | 7,547 | 212 | 575 | 99 | 101 | 514 | 557 | 541 |
| iDB PB bounded | 1,842 | 7,259 | 211 | 568 | 99 | 98 | 524 | 535 | 540 |
| iDB PB adaptive | 1,920 | 7,386 | 224 | 511 | 106 | 105 | 543 | 556 | 529 |
| SQL Server ADO.NET | 2,175 | 17,510 | 241 | 1,001 | 126 | 545 | 1,402 | 2,093 | 3,308 |
| SQL Server Dapper | 2,056 | 15,319 | 256 | 881 | 128 | 341 | 2,513 | 3,720 | 4,725 |
| PostgreSQL | 2,643 | 24,577 | 245 | 841 | 271 | 1,176 | 3,543 | 6,533 | 7,359 |
| MySQL | 3,651 | 31,369 | 443 | 1,507 | 68 | 231 | 837 | 1,520 | 2,444 |
| MongoDB | 2,204 | 12,973 | 150 | 796 | 229 | 909 | 2,743 | 4,716 | 6,316 |

Each of the nine profiles completed 5,760 calls. Readers and writers were separate clients. Each client issued its next call after the previous call completed. The one-reader and eight-reader key waves contained 320 and 768 calls. The corresponding range waves contained 48 and 128 calls. Writer-only waves performed 48 and 192 updates. The mixed waves had 608, 1,216 and 2,432 calls. Increasing the number of clients also increased total work. Compare rates and distributions within each shape.

## Latency at 32 readers and 16 writers

Lower latency is better. Each profile reached 48 overlapping client calls. Overlap is the percentage of the total wave time with at least one read and one update in progress. It includes time waiting for service. It does not imply simultaneous database execution.

| Profile | Wall ms | Median | p95 | p99 | Key p95 | Range p95 | Update p95 | Overlap |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB MP bounded | 4,698.5 | 39.65 | 204.29 | 287.71 | 175.16 | 215.12 | 234.00 | 90.5% |
| iDB MP adaptive | 4,493.0 | 42.02 | 201.26 | 268.24 | 171.66 | 212.12 | 218.58 | 89.8% |
| iDB PB bounded | 4,500.4 | 43.39 | 199.41 | 255.13 | 169.97 | 211.55 | 226.93 | 89.6% |
| iDB PB adaptive | 4,593.2 | 42.32 | 203.35 | 256.42 | 177.64 | 217.92 | 229.16 | 90.4% |
| SQL Server ADO.NET | 735.2 | 0.95 | 77.27 | 181.56 | 8.36 | 190.77 | 39.42 | 86.2% |
| SQL Server Dapper | 514.7 | 1.14 | 36.38 | 49.24 | 21.30 | 58.34 | 38.44 | 95.5% |
| PostgreSQL | 330.5 | 0.77 | 14.67 | 60.85 | 6.36 | 50.93 | 51.52 | 69.1% |
| MySQL | 995.1 | 1.21 | 43.67 | 83.88 | 11.74 | 49.84 | 84.03 | 38.7% |
| MongoDB | 385.1 | 1.77 | 19.96 | 31.16 | 13.05 | 31.16 | 28.45 | 91.2% |

Each reader issued 56 key reads and eight ranges. Each writer issued 24 conditional updates. Clients started together and could finish at different times. Each wave combined 1,792 key reads, 256 range calls and 384 updates. The fixed mix means a slow class can lengthen the wave after other clients finish. Use the operation-specific tail times before drawing conclusions from the overall rate.

### How much concurrency actually occurred?

| Profile | Mean outstanding | Reads | Updates | All 48 | Readers finish, ms | Writers finish, ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB MP bounded | 45.97 | 31.84 | 14.13 | 85.5% | 4,650.5–4,698.3 | 4,030.5–4,254.3 |
| iDB MP adaptive | 45.85 | 31.81 | 14.04 | 85.0% | 4,440.6–4,492.9 | 3,831.1–4,036.4 |
| iDB PB bounded | 45.79 | 31.83 | 13.96 | 84.6% | 4,455.9–4,500.3 | 3,818.0–4,031.5 |
| iDB PB adaptive | 45.96 | 31.84 | 14.11 | 85.4% | 4,547.3–4,593.0 | 3,934.5–4,151.6 |
| SQL Server ADO.NET | 44.65 | 31.29 | 13.36 | 77.3% | 692.6–735.1 | 600.5–634.1 |
| SQL Server Dapper | 43.06 | 27.83 | 15.22 | 68.5% | 378.1–491.5 | 469.1–514.7 |
| PostgreSQL | 36.24 | 20.61 | 15.63 | 27.0% | 146.8–228.4 | 317.1–330.4 |
| MySQL | 26.80 | 11.27 | 15.53 | 21.1% | 278.4–385.3 | 931.7–995.1 |
| MongoDB | 41.62 | 26.13 | 15.49 | 40.3% | 240.0–351.3 | 360.2–385.1 |

Mean outstanding is the time average of client requests in flight across the entire wave, including waits. The harness calculates this from all start and end events and checks it against summed request durations divided by wall time. **All 48** measures the fraction of the wave during which every client had a call outstanding. The last two columns show when the first and last clients in each role finished their assigned work, measured from the shared start.

MessagePack had 46.0 outstanding calls on average. Dapper had 43.1. Both reached 48, even though their server-side execution differed. PostgreSQL and MySQL finished their read streams relatively early. A closed-loop replay with equal work permits these different load profiles. It cannot establish sustainable throughput for a fixed arrival rate or guarantee fairness.

## Why adding writers had little effect

| MessagePack workload | Calls/s | Client median | Client p95 | Host admission median | Host admission p95 | Host save median |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1R | 1,700 | 0.510 | 0.620 | 0.040 | 0.061 | — |
| 8R | 7,809 | 0.774 | 1.811 | 0.458 | 1.335 | — |
| 1R-range | 230 | 3.562 | 4.600 | 0.019 | 0.032 | — |
| 8R-range | 574 | 12.362 | 28.170 | 8.908 | 23.037 | — |
| 1W | 103 | 9.303 | 13.514 | 0.024 | 0.038 | 6.979 |
| 8W | 101 | 78.643 | 82.906 | 66.315 | 70.097 | 7.119 |
| 8R4W | 516 | 11.418 | 51.750 | 8.567 | 45.168 | 7.263 |
| 16R8W | 538 | 20.729 | 98.730 | 17.530 | 90.968 | 7.295 |
| 32R16W | 518 | 39.654 | 204.294 | 36.476 | 193.866 | 7.454 |

On the MessagePack path, the host's median admission interval increased from 0.024 to 66.315 ms when moving from one to eight writers. The median save-command interval changed from 6.979 to 7.119 ms. The admission interval starts when the host processes a renewed hello. It includes account and policy checks, contention for the scope and other pre-dispatch work. The save interval includes host and storage work. Neither is a pure lock or disk measurement. Each typed update also uses other commands. Do not add independent medians.

In a 600-record diagnostic, immediate rejection led to 10 busy retries in the eight-reader key wave and 12 in the eight-writer wave. Waiting for inline reads alone removed the key-read retries. It left 12 writer retries. Both configurations reached 60 password checks and stopped with a busy error as the driver tried to start 16 readers and eight writers. A fresh run with both waits finished all nine waves and passed restart verification. This established a completion difference. A speedup against an incomplete run would be misleading.

### How long did a client need to wait?

Each row used a fresh host with the same 600 records, 48 client connections, a shared data scope and the same MessagePack build. Both host waits used the value shown. The 1,000 ms result for trial 1 is the original small pilot. Later trials varied the order of the 100, 250 and 1,000 ms settings. These small completion checks sit outside the main performance totals.

| Both limits, ms | Trial | Completed waves | Calls in those waves | Busy retries in those waves | Last password count | First unfinished wave | Outcome |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 0 | 1 | 6 | 132 | 29 | 60 | 8R4W | Connection canceled |
| 25 | 1 | 7 | 208 | 17 | 60 | 16R8W | Connection canceled |
| 100 | 1 | 8 | 360 | 0 | 60 | 32R16W | Connection canceled |
| 100 | 2 | 8 | 360 | 0 | 60 | 32R16W | Connection canceled |
| 100 | 3 | 8 | 360 | 0 | 60 | 32R16W | Connection canceled |
| 250 | 1 | 9 | 664 | 0 | 50 | — | Verified |
| 250 | 2 | 9 | 664 | 0 | 50 | — | Verified |
| 250 | 3 | 9 | 664 | 0 | 50 | — | Verified |
| 1000 | 1 | 9 | 664 | 0 | 50 | — | Verified |
| 1000 | 2 | 9 | 664 | 0 | 50 | — | Verified |
| 1000 | 3 | 9 | 664 | 0 | 50 | — | Verified |

At 100 ms, 0 of three runs finished all nine waves and passed restart verification. At 250 ms, 3 of three did. At 1,000 ms, 3 of three did. Cancellation occurred in client connection acquisition after the host had logged 60 password checks. Calls and retries count only completed waves. Even a zero in the retry column can precede failure in the unfinished wave. Password counts include setup. A verified run checked 664 timed calls and the final state after restart.

For a host with a similar arrival pattern and a compatible latency budget, start a staging test at 250 ms for both settings. That was the shortest tested value that consistently completed this small workload. Only the 1,000 ms setting was validated in the 10,000-record comparison. A wait limit bounds admission time separately from the duration of a write. An uncontended request proceeds immediately. A returning connection that receives a busy rejection may have to reconnect and sign in again. Check both limits with the actual traffic, account settings and time budget before deployment. These observations do not identify a universal minimum.

In the 10,000-record comparison, all four native concurrent profiles used both waits. Each completed 5,760 requests with zero busy retries and zero new password requests **during the timed waves**. Each host recorded 50 password checks before restart, covering the loader, 48 clients and a verification client. The host still owns one exclusive lease per data scope. Waiting can occupy connection slots, a timeout can still return busy and scheduling order is not guaranteed.

## Concurrent clients and parallel query execution

| Driver | Statement | DOP min | DOP max | Executions | CPU ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| SQL Server ADO.NET | Key | 1 | 1 | 4,272 | 100.4 |
| SQL Server ADO.NET | Update | 1 | 1 | 912 | 104.6 |
| SQL Server ADO.NET | Range | 1 | 1 | 636 | 1,473.4 |
| SQL Server ADO.NET | Scan | 1 | 1 | 7 | 76.7 |
| SQL Server Dapper | Key | 1 | 1 | 4,272 | 96.1 |
| SQL Server Dapper | Update | 1 | 1 | 912 | 102.9 |
| SQL Server Dapper | Range | 1 | 1 | 636 | 1,255.2 |
| SQL Server Dapper | Scan | 1 | 1 | 7 | 76.3 |

The cached SQL Server key, range and update statements used a degree of parallelism of one. The counters include setup checks, warm-up and verification. They show how these statements executed during this run. They do not mean SQL Server executed only one request at a time. A database can run many serial statements concurrently. For InterfaceDB, the read strategy only governs CPU work inside eligible windows. It cannot remove a shared-scope queue.

## Did the adaptive strategy help?

| Load | MP/s | Adaptive/s | Rate Δ | p95 Δ | PB/s | Adaptive/s | Rate Δ | p95 Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1R | 1,700 | 1,739 | +2.3% | -1.6% | 1,842 | 1,920 | +4.2% | -3.6% |
| 8R | 7,809 | 7,547 | -3.3% | +0.8% | 7,259 | 7,386 | +1.8% | +0.8% |
| 1R-range | 230 | 212 | -8.0% | +44.8% | 211 | 224 | +6.3% | -18.2% |
| 8R-range | 574 | 575 | +0.2% | -11.8% | 568 | 511 | -10.0% | +0.5% |
| 1W | 103 | 99 | -4.0% | -17.6% | 99 | 106 | +7.6% | -1.9% |
| 8W | 101 | 101 | -0.0% | +2.0% | 98 | 105 | +7.0% | -4.1% |
| 8R4W | 516 | 514 | -0.3% | +1.0% | 524 | 543 | +3.7% | -3.3% |
| 16R8W | 538 | 557 | +3.5% | -4.8% | 535 | 556 | +3.8% | -1.7% |
| 32R16W | 518 | 541 | +4.6% | -1.5% | 540 | 529 | -2.0% | +2.0% |

Throughput changes are relative to the bounded row with the same serializer. Positive rate deltas and negative latency deltas are favorable. At 48 clients, MessagePack changed by +4.6% and Protobuf by -2.0%. A single run does not establish a universal benefit. Small point operations are not split into decode workers, so variation there is a useful control.

### Separate read-only experiment

| Engine | Readers | Normal calls/s | Adaptive calls/s | Rate Δ | Longer calls/s | Adaptive calls/s | Rate Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| SegmentCore | 1 | 175.7 | 175.9 | +0.1% | 198.2 | 195.4 | -1.4% |
| SegmentCore | 8 | 327.3 | 335.5 | +2.5% | 528.2 | 553.8 | +4.8% |
| SegmentCore | 16 | 285.6 | 250.2 | -12.4% | 466.7 | 465.0 | -0.4% |
| Atlas | 1 | 174.5 | 162.5 | -6.9% | 200.1 | 194.8 | -2.7% |
| Atlas | 8 | 340.8 | 398.6 | +17.0% | 523.6 | 503.8 | -3.8% |
| Atlas | 16 | 337.7 | 368.4 | +9.1% | 421.8 | 419.5 | -0.5% |

The HTTPS experiment used 2,400 objects and 50,688 checked queries. It compared an early version of the adaptive logic with the previous scheduling before deciding whether to make it the default. Two runs per variant exercised one, eight and sixteen readers in both directions. Each step read a 228-row range, a 779-row conjunction and all 2,400 objects. Rates divide the combined request count by the sum of elapsed times.

Normal tiering used 96 queries per shape per step. The longer diagnostic ran 256 and disabled tiered compilation for both variants. Compare variants within a run type. Runtime options and sample length changed together across run types. In the longer check, eight-reader SegmentCore gained 4.8% while Atlas lost 3.8%. At sixteen readers both were within 1% of their controls. The measured range of outcomes argues for retaining a configurable choice.

## Single-client reads · median time per completed call

| Profile | Key | Exact | Range 948 | Ordinal prefix 1,000 | Ordinal suffix 20 | Contains 39 | Two filters 3,251 | All 10,000 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB MP saved | 0.550 | 0.945 | 8.615 | 7.401 | 1.177 | 1.344 | 22.396 | 61.964 |
| iDB MP adaptive | 0.518 | 0.874 | 7.441 | 6.823 | 1.138 | 1.414 | 19.943 | 61.075 |
| iDB MP memory | 0.557 | 0.929 | 8.551 | 8.213 | 1.285 | 1.382 | 22.978 | 65.553 |
| iDB PB saved | 0.556 | 0.929 | 7.592 | 7.068 | 1.120 | 1.394 | 19.201 | 53.629 |
| iDB PB adaptive | 0.522 | 0.915 | 7.616 | 7.776 | 1.193 | 1.433 | 21.417 | 56.570 |
| iDB PB memory | 0.589 | 0.890 | 8.496 | 8.660 | 1.490 | 1.475 | 22.029 | 64.027 |
| SQL Server ADO.NET | 0.421 | 0.494 | 3.857 | 4.430 | 3.275 | 2.691 | 10.421 | 35.282 |
| SQL Server Dapper | 0.439 | 0.505 | 3.329 | 3.641 | 3.041 | 2.576 | 9.116 | 32.052 |
| SQL Server bulk copy | — | — | — | — | — | — | — | — |
| PostgreSQL | 0.324 | 0.351 | 2.739 | 2.534 | 1.495 | 1.863 | 6.255 | 17.442 |
| MySQL | 0.262 | 0.283 | 2.589 | 2.875 | 3.295 | 3.899 | 8.098 | 17.543 |
| MongoDB | 0.429 | 0.455 | 7.422 | 4.157 | 5.128 | 5.981 | 14.460 | 30.166 |
| RavenDB | 0.532 | 0.567 | 18.852 | 12.937 | 7.938 | 103.088 | 43.169 | 54.646 |
| CouchDB | 1.256 | 1.272 | 271.118 | 294.423 | 2,647.477 | 2,637.687 | 1,673.729 | 1,499.594 |
| Couchbase Server | 0.263 | 0.297 | 45.981 | 23.473 | 22.018 | 22.938 | 120.930 | 378.856 |
| iDB SegmentCore HTTPS | 0.483 | 0.585 | 9.465 | 7.693 | 0.964 | 1.569 | 24.109 | 82.274 |
| iDB Atlas HTTPS | 0.518 | 0.586 | 9.126 | 6.996 | 0.892 | 1.409 | 27.091 | 74.773 |
| iDB File HTTPS | 0.449 | 0.579 | 13.590 | 9.885 | 0.907 | 1.365 | 35.827 | 137.121 |
| SQLite HTTPS | 0.504 | 0.575 | 7.261 | 7.074 | 1.740 | 2.023 | 22.446 | 62.689 |
| SQLite Dapper HTTPS | 0.435 | 0.493 | 6.853 | 5.516 | 1.586 | 1.994 | 18.394 | 49.161 |
| LiteDB HTTPS | 0.580 | 0.575 | 8.922 | 6.130 | 12.074 | 17.677 | 22.597 | 76.892 |
| Couchbase Lite HTTPS | 0.478 | 0.498 | 12.308 | 10.263 | 3.397 | 3.698 | 35.245 | 112.284 |

Native saved and adaptive rows use durable SegmentCore with an encrypted search checkpoint. Memory refers only to the absence of a persisted index checkpoint. HTTPS rows include the gateway. SQL Server bulk copy participates only in batch inserts.

The MessagePack saved-index range took 8.615 ms against 3.329 for SQL Server Dapper. Ordinal suffix took 1.177 against 3.041 ms. Contains took 1.344 against 2.576 ms. These are distinct query shapes. Matching output on this fixture does not guarantee equivalent collations or text behavior on other data.

## Writes, existence and missing keys

| Profile | Create | Update | Delete | Exists | Miss | Insert 200 | Batch objects/s |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB MP saved | 10.218 | 9.685 | 9.272 | 1.334 | 0.486 | 13.557 | 12,751 |
| iDB MP adaptive | 9.364 | 9.308 | 8.815 | 1.342 | 0.453 | 13.255 | 12,887 |
| iDB MP memory | 8.902 | 9.269 | 8.699 | 1.342 | 0.430 | 13.670 | 12,000 |
| iDB PB saved | 9.661 | 9.576 | 9.223 | 1.391 | 0.448 | 13.516 | 11,928 |
| iDB PB adaptive | 9.278 | 9.197 | 8.781 | 1.348 | 0.430 | 13.009 | 12,317 |
| iDB PB memory | 9.218 | 9.705 | 9.003 | 1.481 | 0.481 | 13.269 | 11,922 |
| SQL Server ADO.NET | 7.026 | 7.231 | 7.057 | 0.409 | 0.378 | 76.344 | 2,621 |
| SQL Server Dapper | 7.216 | 7.271 | 7.175 | 0.414 | 0.404 | 49.858 | 3,381 |
| SQL Server bulk copy | — | — | — | — | — | 21.953 | 6,314 |
| PostgreSQL | 3.427 | 3.469 | 3.463 | 0.299 | 0.301 | 8.145 | 21,331 |
| MySQL | 12.514 | 13.177 | 12.697 | 0.220 | 0.229 | 20.513 | 5,502 |
| MongoDB | 3.629 | 3.792 | 3.708 | 0.371 | 0.364 | 10.634 | 17,554 |
| RavenDB | 14.171 | 13.821 | 15.087 | 0.460 | 0.400 | 21.693 | 7,414 |
| CouchDB | 16.201 | 17.241 | 16.806 | 1.161 | 1.310 | 41.261 | 4,771 |
| Couchbase Server | 0.297 | 0.291 | 0.299 | 0.200 | 0.198 | 10.859 | 9,961 |
| iDB SegmentCore HTTPS | 7.411 | 7.455 | 7.388 | 0.358 | 0.345 | 32.142 | 5,429 |
| iDB Atlas HTTPS | 6.854 | 7.227 | 6.899 | 0.359 | 0.329 | 13.293 | 7,890 |
| iDB File HTTPS | 17.757 | 17.865 | 11.370 | 0.345 | 0.333 | 1,395.018 | 139 |
| SQLite HTTPS | 6.975 | 7.015 | 6.976 | 0.392 | 0.383 | 15.853 | 11,514 |
| SQLite Dapper HTTPS | 7.077 | 6.995 | 6.925 | 0.365 | 0.398 | 41.379 | 4,645 |
| LiteDB HTTPS | 0.634 | 0.616 | 0.648 | 0.421 | 0.432 | 35.342 | 5,324 |
| Couchbase Lite HTTPS | 0.525 | 0.565 | 0.551 | 0.375 | 0.379 | 11.255 | 14,496 |

Batch throughput divides 10,000 inserted records by the sum of the 50 measured insert calls. It includes the first batch. All other latencies are medians. A separate round of validation verified the complete data before and after reopening.

## Existing records followed by queries

| Profile | Save 200 | Next exact | Next range | Entire wave | Best | Worst |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB MP saved | 13.028 | 4.206 | 4.349 | 22.709 | 20.996 | 27.636 |
| iDB MP adaptive | 14.600 | 3.695 | 5.711 | 24.226 | 20.677 | 36.437 |
| iDB MP memory | 13.118 | 3.954 | 4.251 | 21.803 | 20.489 | 28.529 |
| iDB PB saved | 14.336 | 4.724 | 5.674 | 25.764 | 22.608 | 43.400 |
| iDB PB adaptive | 13.163 | 4.581 | 5.403 | 23.977 | 21.798 | 38.419 |
| iDB PB memory | 12.658 | 4.228 | 4.590 | 22.496 | 20.940 | 37.221 |
| SQL Server Dapper | 14.946 | 0.542 | 2.936 | 19.054 | 18.462 | 27.166 |
| MongoDB | 26.963 | 0.542 | 4.916 | 33.453 | 32.432 | 35.394 |

Each of eight timed waves followed one excluded warm-up. The driver edited 200 identities, alternated their range membership, read one exact result and then queried the range. It checked all records again outside the timer. Each native save took five protocol commands. Dapper used a transaction with a table-valued parameter and an additional rollback check. MongoDB used ordered conditional updates with journal acknowledgement, with no guarantee of atomicity across documents.

MessagePack saved the changes in 13.028 ms compared with 14.946 ms for Dapper. The full sequence took 22.709 ms and 19.054 ms respectively. The combined median measures complete waves, so it need not equal the sum of independent medians.

## First use and later reads

| Profile | First range | Culture prefix | Culture suffix | Later range 951 | Later prefix 980 | Later two filters 3,258 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB MP saved | 307.634 | 9.995 | 3.779 | 5.442 | 5.364 | 16.934 |
| iDB MP adaptive | 287.503 | 9.252 | 3.655 | 7.244 | 7.058 | 20.945 |
| iDB MP memory | 321.128 | 9.553 | 3.555 | 5.600 | 5.691 | 18.652 |
| iDB PB saved | 304.217 | 10.188 | 3.917 | 7.057 | 7.411 | 21.582 |
| iDB PB adaptive | 305.638 | 10.598 | 3.864 | 5.818 | 5.967 | 19.742 |
| iDB PB memory | 303.160 | 11.402 | 3.369 | 5.395 | 5.421 | 16.657 |
| SQL Server ADO.NET | 16.731 | 3.715 | 2.883 | 2.652 | 2.765 | 7.854 |
| SQL Server Dapper | 16.772 | 3.299 | 2.896 | 3.288 | 3.291 | 9.281 |
| PostgreSQL | 3.463 | 2.461 | 1.472 | 2.510 | 2.477 | 5.796 |
| MySQL | 3.640 | 2.599 | 3.434 | 2.060 | 2.129 | 8.040 |
| MongoDB | 9.103 | 4.014 | 4.948 | 4.230 | 4.188 | 14.353 |
| RavenDB | 54.511 | 11.781 | 8.229 | 9.227 | 10.447 | 38.754 |
| CouchDB | 1,696.764 | 281.846 | 2,658.647 | 261.604 | 279.558 | 1,744.748 |
| Couchbase Server | 48.127 | 24.013 | 20.881 | 22.721 | 23.464 | 121.360 |
| iDB SegmentCore HTTPS | 37.768 | 10.235 | 1.742 | 6.351 | 6.455 | 20.800 |
| iDB Atlas HTTPS | 36.496 | 8.605 | 1.263 | 6.254 | 6.380 | 19.465 |
| iDB File HTTPS | 28.691 | 10.615 | 1.548 | 7.309 | 7.624 | 27.302 |
| SQLite HTTPS | 8.556 | 7.026 | 1.621 | 4.465 | 4.439 | 13.529 |
| SQLite Dapper HTTPS | 8.740 | 5.668 | 1.553 | 4.034 | 3.979 | 13.493 |
| LiteDB HTTPS | 19.376 | 5.801 | 11.726 | 5.217 | 5.166 | 22.716 |
| Couchbase Lite HTTPS | 14.128 | 10.496 | 3.476 | 8.667 | 8.940 | 29.729 |

First range is one observation after loading the store and checking the complete contents. It can include index construction. The later reads were interleaved after updates, deletes and inserts with 30 samples per shape. The change in result counts matters. Compare the same column between profiles. Culture-sensitive string operations preserve their original semantics.

## Before the work and after it

| Operation | MP before | MP bounded | MP adaptive | MP Δ | PB before | PB bounded | PB adaptive | PB Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Hit | 0.607 | 0.550 | 0.518 | -5.9% | 0.537 | 0.556 | 0.522 | -6.0% |
| Exact | 1.164 | 0.945 | 0.874 | -7.5% | 0.892 | 0.929 | 0.915 | -1.6% |
| Range | 13.530 | 8.615 | 7.441 | -13.6% | 8.370 | 7.592 | 7.616 | +0.3% |
| Conjunction | 21.952 | 22.396 | 19.943 | -11.0% | 21.929 | 19.201 | 21.417 | +11.5% |
| All | 87.232 | 61.964 | 61.075 | -1.4% | 64.191 | 53.629 | 56.570 | +5.5% |
| WarmRange | 4.332 | 5.442 | 7.244 | +33.1% | 5.589 | 7.057 | 5.818 | -17.6% |
| WarmConjunction | 13.977 | 16.934 | 20.945 | +23.7% | 18.574 | 21.582 | 19.742 | -8.5% |
| OrdinalSuffix | 1.053 | 1.177 | 1.138 | -3.3% | 1.125 | 1.120 | 1.193 | +6.6% |
| Contains | 1.206 | 1.344 | 1.414 | +5.2% | 1.488 | 1.394 | 1.433 | +2.8% |
| Update | 10.861 | 9.685 | 9.308 | -3.9% | 10.188 | 9.576 | 9.197 | -3.9% |
| Insert200 | 15.652 | 13.557 | 13.255 | -2.2% | 13.994 | 13.516 | 13.009 | -3.8% |

Before uses the same-day native control taken before these changes. Bounded and adaptive are the two final scheduling choices. Delta compares adaptive with the final bounded configuration. Lower is better. The earlier runs used the same records, trace and validation. With MessagePack the adaptive strategy cut the first repeated 948-row median by 13.6% relative to bounded scheduling but increased the later 951-row median by 33.1%. The two populations differ, and the comparison within each pair is based on the same operations. They were separate processes at different times. The MessagePack 948-row range moved from 13.530 to 8.615 ms, while the later 951-row range moved from 4.332 to 5.442 ms. That reversal is a reason to avoid attributing the whole difference to the code.

## Restart with and without index checkpoints

| Profile | Saved MiB | Host close | Store open | Index open | Host query | Through first exact | Warm host |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| iDB MP saved | 1.11 | 54.48 | 226.43 | 33.69 | 188.69 | 752.49 | 472.91 |
| iDB MP adaptive | 1.11 | 43.66 | 210.10 | 30.23 | 193.77 | 773.21 | 530.00 |
| iDB MP memory | 0.00 | 3.46 | 214.72 | 0.39 | 336.33 | 934.22 | 491.53 |
| iDB PB saved | 1.11 | 47.25 | 201.92 | 31.57 | 238.48 | 886.02 | 515.54 |
| iDB PB adaptive | 1.11 | 45.45 | 205.71 | 27.46 | 219.75 | 841.56 | 516.95 |
| iDB PB memory | 0.00 | 4.36 | 214.83 | 0.38 | 301.32 | 926.30 | 517.88 |

Every saved profile wrote and restored its checkpoint. Every memory profile reopened durable data with no checkpoint. Host query is the first server query. Through first exact starts before creating a client on that restarted host and includes the host query, login and the complete exact result. Warm host uses another new client after verification. These are separate observations with potentially warm filesystem caches.

### Which indexes actually ran

| Shape | Rows | Index calls | Property predicates | Protocol requests |
| --- | ---: | ---: | ---: | ---: |
| Exact | 1 | 1 | Equal | 1 |
| Range | 1,133 | 1 | GreaterThanOrEqual | 2 |
| Conjunction | 3,328 | 2 | Equal + GreaterThanOrEqual | 4 |
| OrdinalPrefix | 980 | 1 | StartsWith | 1 |
| OrdinalSuffix | 20 | 1 | EndsWith | 1 |
| Contains | 38 | 1 | Contains | 1 |
| Prefix | 980 | 0 | None | 1 |
| Suffix | 20 | 0 | None | 1 |

These observations follow the 200-object edit waves. They use a different population from the earlier table. The final two rows are the culture-sensitive overloads. No property-index call means no call to the probed property-index implementation. It does not imply that the host transferred the entire dataset.

## Correctness and scope

- All 31 small profiles passed, with 1,686 single-client and 5,976 concurrent calls. Full profiles used the same verified builds as their small checks. The single-client sequence contained 11,012 timed calls and 192 additional edit and search calls. The concurrent sequence contained 51,840 calls. No timing was removed as an outlier.
- Twenty-one general single-client profiles made 522 measured calls each, including 200 key hits, ten exact searches, ten ranges, five per other main read shape, 40 updates, 20 each of existence, delete, miss and insert, 50 insert batches and the first-use and later calls. Bulk copy made 50 insert calls. All returned objects were checked for key, name, age, role, content and application revision. Native checks included envelope identity and revision metadata.
- In each mixed wave, one in four read calls deliberately targeted a record being updated in that wave. Including incidental hits, the verifier saw 3,094 complete old records and 5,825 complete new ones. During an overlapping update either committed version was permitted. A read starting after a successful update had to see the replacement. A read that ended before the update began had to see the original. There were no partial or out-of-window values.
- Each concurrent profile exercised 912 distinct updates. Records being edited stayed outside the range predicate, so every range had 948 known results. After each write wave, on another connection and after a server process restart, the driver verified the full expected data. All nine final digests agreed. Both SQL Server containers reported exit 137 following the 60-second stop request after timing. Both recovered all acknowledged data. Native hosts closed in an orderly way. These checks do not establish power-loss durability.
- This workload did not pit writers against each other on the same key, move records into or out of the range during concurrent reads, simulate mobile interruptions, test independent tenants under load, or prove fairness under continuous arrivals. Correctness checks on this dataset do not prove every isolation property.

## What ran

- Separate Linux containers for the application and the server on a Windows host. Release, .NET 10.0.12, four CPUs and 2,100 MiB per container. These are resource limits. CPU cores were not pinned or reserved. Each profile passed a 600-record check before its single 10,000-record run. Only one measured profile ran at once.
- The same synthetic six fields, seeded key order and result checks were used within each comparison. Writes start with objects ready. The timer includes parameter binding or serialization, network traffic, execution, acknowledgement and full result materialization. External verification follows the call timer. Driver checks can occur inside a call. Single-client rates sum the call durations. Concurrent rates use the wave wall clock, including validation and loop overhead.
- Native TCP used SegmentCore, TLS with password verification once per physical connection, one shared data scope, metadata-only caching, durable mutation write-ahead logging with explicit flushes and plain record bodies. The driver used discovery login, inline reads, keyed reads, read-ahead, 1,024-item pages, commit cursors, server search and bounded parallel decoding and cold index construction. MP is MessagePack. PB is Protobuf over the same TCP protocol. This was not a gRPC service test.
- Native saved and adaptive profiles retained a separate encrypted search checkpoint. Memory kept live indexes without a saved checkpoint. The records remained durable throughout. Single-client profiles used 16 connection slots and zero wait. The concurrent native profiles allowed 128 connections, 64 idle sessions and no subscription slots. The two wait limits were 1,000 ms. All used the same password protections. No JWT, tenant policy or subscriber traffic was measured.
- SQL Server 2022 Developer used encrypted TCP, SQL login, a trusted lab certificate and delayed durability disabled. ADO.NET and Dapper used Microsoft.Data.SqlClient without pooling. PostgreSQL used TLS, synchronous commit and fsync. MySQL used TLS and InnoDB flush mode 1. MongoDB used SCRAM, TLS and single-node journal acknowledgement. Each database kept its own execution planner. No MAXDOP hint or benchmark-only engine policy was imposed.
- HTTPS profiles use a separate JSON gateway with Basic authentication. Its SegmentCore and Atlas providers used write-through mutation logs and disabled background maintenance. File used durable publication. SQLite used WAL with FULL synchronous mode. Gateway timings include serialization and transport. They cannot be subtracted from native timings to isolate a storage engine.
- RavenDB used a client certificate and non-stale waits. CouchDB used HTTPS with ordinary bulk acknowledgements. Couchbase Server used authenticated isolated networking without TLS, default acknowledgements, up to 12 concurrent inserts and RequestPlus queries. These are different acknowledgement and security contracts. Avoid treating all database configurations as interchangeable.
- No in-process InterfaceDB measurement is included. One pass is descriptive. Keys, caches, run order, filesystem state, contention and runtime warm-up can shift these numbers. Operations with only five samples have the maximum as their nearest-rank p95. This does not qualify power loss, sustained saturation, larger datasets or WAN conditions.

## What to do next

1. Keep bounded scheduling for general use. For a deployment with repeated busy responses, try short admission waits on an authenticated test host and watch password checks, lease waiters, idle slots and update p95. Retain the default when there is no contention. The one-second setting deliberately provided headroom for this test.
2. Profile the exclusive lease before changing it. Separate scope wait, revision validation, write-ahead log flush, index publication and acknowledgement. A terminal inline read already releases its lease once the validated reply is owned. Measure the additional time the write lease spans between protocol commands. Explore reducing that interval while holding the revision guard through commit and preserving the original object until publication.
3. At the same total client count, compare one shared scope with genuinely independent authorized scopes. Add simultaneous edits to the same record, scans crossing a range boundary, long-running readers and traffic with a fixed arrival rate. Do not treat partitioning as a free way to split data that must be shared.
4. For specialized worker policies, evaluate a latency-sensitive host and a batch-heavy host separately. Require repeatable improvements in both end-to-end throughput and tail latency on the target workload. Check CPU cost, memory, ordering, cancellation and full restart validation before changing any default.

The [Blocks and File concurrency experiment](block-concurrency.md) uses different storage paths and a small warm working set. Its rates are separate from these network results.
