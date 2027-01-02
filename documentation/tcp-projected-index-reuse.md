<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Reusing projected TCP indexes

23 December 2026 · SegmentCore · Windows 10 Pro x64, build 19045 · .NET 10.0.14

**Recommendation.** Enable reuse for frequent searches of a stable, unencrypted
view when every authorized reader of a partition sees the same indexed values. An exact
expression over 10,000 records took 1.06 ms with a warm index. Building a fresh reusable
index took 214.76 ms. If the application knows the physical record ID, the direct read
remains the better option. See [configuration and eligibility](tcp-repository.md#server-side-search).

**Scope of the measurements.** The timing runs below used one account and an earlier
build that retained a separate index set for each account and partition. The current
host shares an index set among authorized readers of the same data partition. In the
follow-up functional check, four successive logins to one shared dataset with one
available slot required one full read, down from four. Searches over two families
and two visible fields created four property indexes, down from ten with two slots.
Cross-account edits and deletes using another caller's proof were denied. A separate
128-row TLS password check built six property indexes, indexed 128 rows on the first
search, indexed zero on the next four search types and refreshed one changed key.
These checks measure work. The timing tables still describe the original build.

## How the work changed

The default builds just the indexes needed for one validated predicate. It projects
every authorized record again on each search. The optional path builds all visible,
indexed scalar fields once per retained dataset, then checks the
change cursor and committed revision on each subsequent search. It reads changed
records and fetches only the current matches. A view already read in this operation
can be returned without a second storage read. Each hit gets a current identity proof.
The option changes neither the TCP protocol nor the client's expression.

| Fixture | Queries including warmups | Property indexes built, default / reuse | Rows decoded for indexing, default / reuse | Rows reindexed after repeated saves to one key |
|---|---:|---:|---:|---:|
| 200 MessagePack | 220 | 220 / 6 | 44,000 / 200 | 200 / 1 |
| 200 Protobuf | 220 | 220 / 6 | 44,000 / 200 | 200 / 1 |
| 10,000 MessagePack | 50 | 50 / 6 | 500,000 / 10,000 | 10,000 / 1 |

The last column is a separate search after 44 saves at 200 rows or 10 saves at
10,000 rows, including warmups. Every run verified the latest full object, storage
key and revision. These counts cover the host's view decoder for building indexes.
They exclude work to read, project, sign, send and materialize the returned objects.

## Repeated searches

Times are milliseconds per public repository call. The default and reuse columns
show medians. Each case used the same transport binary. Allocation covers the
average managed bytes allocated by the process per call, including both TCP peers.

### 10,000 records with MessagePack

| Query | Matches | Default | Reuse | Median reduction | Default p95 | Reuse p95 | Allocation reduction |
|---|---:|---:|---:|---:|---:|---:|---:|
| Exact ID expression | 1 | 116.039 | 1.060 | 99.1% | 126.779 | 1.333 | 99.8% |
| Age range | 948 | 108.655 | 14.447 | 86.7% | 117.856 | 31.522 | 88.2% |
| Ordinal prefix | 100 | 85.915 | 2.227 | 97.4% | 104.356 | 2.417 | 98.4% |
| Ordinal suffix | 20 | 62.691 | 1.161 | 98.1% | 71.805 | 1.312 | 99.6% |
| Ordinal contains | 39 | 53.108 | 1.617 | 97.0% | 64.007 | 4.497 | 99.4% |

This is a single short pass with seven measured calls per operation. The p95 is
the slowest sample. The default got faster as the run progressed. A later exact
lookup that also rebuilt the default index took 48.22 ms at the median. The
difference between that and the earlier 116.04 ms is a reason to avoid treating
the percentages as general speedups. Even using the later measurement, repeatedly
decoding the full collection costs much more than reusing a valid index.

### 200 records with MessagePack

| Query | Matches | Default | Reuse | Median reduction | Default p95 | Reuse p95 | Allocation reduction |
|---|---:|---:|---:|---:|---:|---:|---:|
| Exact ID expression | 1 | 2.402 | 0.681 | 71.7% | 3.182 | 0.902 | 92.2% |
| Age range | 18 | 2.446 | 0.966 | 60.5% | 2.618 | 1.199 | 82.1% |
| Ordinal prefix | 100 | 2.972 | 1.806 | 39.3% | 3.704 | 2.120 | 52.1% |
| Ordinal suffix | 1 | 2.508 | 0.709 | 71.7% | 3.179 | 0.919 | 92.0% |
| Ordinal contains | 1 | 2.454 | 0.672 | 72.6% | 3.071 | 0.926 | 92.2% |

### 200 records with Protobuf

| Query | Matches | Default | Reuse | Median reduction | Default p95 | Reuse p95 | Allocation reduction |
|---|---:|---:|---:|---:|---:|---:|---:|
| Exact ID expression | 1 | 2.414 | 0.792 | 67.2% | 3.399 | 1.004 | 91.8% |
| Age range | 18 | 2.564 | 1.056 | 58.8% | 3.076 | 1.327 | 81.8% |
| Ordinal prefix | 100 | 2.958 | 1.923 | 35.0% | 3.968 | 2.229 | 52.3% |
| Ordinal suffix | 1 | 2.551 | 0.765 | 70.0% | 3.568 | 1.024 | 91.7% |
| Ordinal contains | 1 | 2.882 | 0.775 | 73.1% | 3.276 | 1.086 | 91.8% |

Both 200-row fixtures used 41 timed calls per operation. The serializer column
identifies the host storage codec. The typed transport projects the same six-field
record view and the client materializes complete objects with either storage codec.

## First use and memory

Paired values show default / reuse. The first exact search includes runtime startup
work for that query. Setup covers initial client discovery and authentication. A
separate fresh-index series followed the timed operations. Two already authenticated
clients alternated batch limits of 512 and 511, forcing the directory to be rebuilt.
The runner checked a full pass over all rows every time, with no password requests
in the rebuild timers. The reported medians cover nine builds at 200 rows and seven
at 10,000 rows.

| Fixture | Client setup ms | First exact ms | Fresh index + exact ms | Peak process MiB |
|---|---:|---:|---:|---:|
| 200 MessagePack | 292.02 / 291.26 | 47.64 / 60.44 | 2.40 / 3.40 | 77.16 / 74.06 |
| 200 Protobuf | 299.86 / 300.08 | 49.28 / 63.02 | 2.68 / 3.49 | 81.48 / 76.42 |
| 10,000 MessagePack | 288.40 / 296.12 | 168.57 / 273.00 | 48.22 / 214.76 | 154.59 / 163.87 |

At 10,000 rows, a fresh reusable index added about 167 ms against the later default
rebuild. This fixture builds six property indexes instead of one for the first exact
query. The peak working set rose by 9.27 MiB in that run. Peak process memory includes
the client, host, runtime and test data. It cannot tell us the size of one idle
index. Budget for active work and each retained data partition separately.
Frequently changing scopes or limits, eviction and expired history all reduce reuse.

**Approximate break-even for repeated exact expressions.** With a running process
and an empty index, five default lookups at the later 48.22 ms median would cost
about 241 ms. One reusable build and four warm lookups would cost about 219 ms.
At 200 rows the same estimate favors reuse by the second lookup for either codec.
These are sums of medians under unchanged data and no eviction. They do not predict
a specific production threshold or guarantee first-use latency.

## Controls

Median milliseconds per call, default / reuse. These operations do not execute a
projected search. Keep them in view when interpreting differences between processes.

| Operation | 200 MessagePack | 200 Protobuf | 10,000 MessagePack |
|---|---:|---:|---:|
| Unchanged delta | 0.526 / 0.523 | 0.677 / 0.595 | 0.520 / 0.619 |
| Get by physical record ID | 0.509 / 0.523 | 0.703 / 0.599 | 0.433 / 0.633 |
| Get by storage key | 0.687 / 0.714 | 0.936 / 0.894 | 0.565 / 0.955 |
| Save existing | 1.726 / 1.713 | 2.081 / 1.867 | 1.522 / 2.082 |
| One-key delta | 0.777 / 0.810 | 0.996 / 0.830 | 0.604 / 0.919 |

The 10,000-row controls were all slower in the reuse process. The 200-row controls
moved in both directions. The measurements do not isolate a cause for the control
differences. The current change is a search optimization. There is no evidence here
of a write improvement or a new ranking against another database.

## Method and safeguards

- The [typed TCP runner](../StorageBenchmarks.Transactions/ProductionGate/TypedTcpComparison.cs)
  used a real loopback TLS connection with a password login per connection. Both peers
  ran in one process. The test used one shared, synthetic dataset per run, 256-row pages,
  SegmentCore durable participant commits with WriteThrough, and the managed index factory.
  Optional telemetry, notifications and storage encryption were off for timing. Authorization,
  record projections, proof checks, revision checks and object verification stayed on.
- Each workload used three warmups. Timers include the typed request, transport, storage
  work, client object creation and field checks. Each run also checked the initial and final
  snapshots, deltas and advancing revisions. The default ran first. This local experiment
  says little about WAN delay, high write rates or contention among many accounts.
- Targeted tests cover the same ID in two groups, two users in one family, rejected
  cross-user proofs, permission changes during reads, partial client predicates, paging,
  updates, deletes, missing or stale rows, bounded eviction, expired history and changed
  snapshot limits. A warm miss still rejects missing or lowered revision clocks and
  invalid change cursors. A separate encrypted 128-row smoke run kept temporary indexes.
- [Raw latency samples and counters](measurements/tcp-projected-reuse-20261223.csv)
  include the runtime transport module ID, per-query startup timings, cold rebuild
  samples, allocation and process peaks. The sequence column lists individual calls
  in order. [Runner switches](../StorageBenchmarks.Transactions/ProductionGate/SQL_COMPARISON.md)
  document reproduction. Add `--reuse-projected-index` to the otherwise identical
  `--typed-tcp-comparison --server-search --record-access --auth=password --features=none --measure-index-build`
  command. Use `--records=200 --iterations=41` with and without `--protobuf`, or
  `--records=10000 --iterations=7` with MessagePack. Provide a unique `--output` file
  and a per-task temporary directory for each trial.
