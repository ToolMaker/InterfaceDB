<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Projected TCP search measurements

23 December 2026 · SegmentCore · 200 records · Windows · .NET 10.0.14

This follows the [service lifetime comparison](dependency-injection-lifetimes.md).
The five searches returned identical record counts and passed the full-field checks
before and after the changes. Median latency fell by 25.5% to 66.3% on this fixture.

## What changed

The previous typed benchmark captured the exact ID through two compiler-generated
objects. The translator recognized only the first level. A small diagnostic run
showed no host index for that operation. The translator now reads bounded chains
of compiler-generated instance fields. It leaves application getters and
unsupported expressions on the client.

The host used to rebuild all six eligible property indexes for each projected
search that reached it. The host now selects the fields and modes from its own
validated query, including repeated conditions on a field. The built-in planner
and the registered index factory still perform the search. The host continues to
read and project the authorized collection for each request. It keeps no
projected index or result across leases in this default configuration. The
[later reuse trial](tcp-projected-index-reuse.md) measures a separate host opt-in.

A mixed predicate can now use an indexed condition on the host and finish on
the client. The single-property timings below do not measure the potential
network savings of that feature. See [the query rules](tcp-repository.md#server-side-search).

## Results

All latency columns are milliseconds per call. Allocation is the average change
in process-wide managed allocation per call, including both ends of the loopback
test. It is neither a peak memory measurement nor an estimate of retained objects.

| Search | Rows | Median before | Median after | Lower median | p95 before | p95 after | Lower allocation |
|---|---:|---:|---:|---:|---:|---:|---:|
| Exact ID expression | 1 | 7.4077 | 2.4975 | 66.3% | 10.4146 | 3.4315 | 52.9% |
| Age range | 18 | 3.8198 | 2.5113 | 34.3% | 4.8481 | 2.8610 | 48.7% |
| Ordinal prefix | 100 | 4.2710 | 2.9475 | 31.0% | 5.8552 | 3.6850 | 42.8% |
| Ordinal suffix | 1 | 3.5763 | 2.6626 | 25.5% | 5.1414 | 3.5802 | 44.2% |
| Ordinal contains | 1 | 3.4868 | 2.5715 | 26.3% | 4.6939 | 3.3084 | 41.1% |

The total count of host property indexes went from 1,056 to 220 over five
workloads with 44 calls each, including warmups. The first run used the original
benchmark with its aggregate counter. A separate 128-row probe recorded the old
breakdown by operation. Of six calls per operation, exact created zero indexes
and each other operation created 36. After the changes all five created six
each in the small probe and 44 each in the 200-row run. These are property index
constructions. Only the traces in tests establish which index operators ran.

| Other operation | Median before | Median after | p95 before | p95 after |
|---|---:|---:|---:|---:|
| No changes since cursor | 0.5370 | 0.5522 | 0.6627 | 0.7133 |
| Get by physical record ID | 0.5345 | 0.5769 | 0.6512 | 0.6633 |
| Get by storage key | 0.7402 | 0.7910 | 0.8638 | 0.8796 |
| Save existing | 1.7304 | 1.7546 | 4.9928 | 5.0423 |
| One changed record | 0.8084 | 0.8150 | 0.9278 | 1.0282 |

Those five controls had higher medians by 0.007–0.051 ms. One run per build
cannot establish a cause. Direct record ID reads still have the lowest median
when the caller already knows the authorized physical ID.

## Method and limits

The [typed runner](../StorageBenchmarks.Transactions/ProductionGate/TypedTcpComparison.cs)
used one loopback TLS client and a password login per connection, shared data,
MessagePack, the host-owned projection, 256-item pages, three warmups and
41 measured calls per operation. It checked the results inside each search timer.
The timer covers the public call, transport, object creation and those checks.
The initial and final snapshots, fields, revisions and change cursors passed.
A separate 128-row Protobuf smoke run also passed. No Protobuf speedup is inferred.

Use a new output file each time and direct scratch storage to a task-specific folder.
Run from the source root.

```powershell
dotnet run --project StorageBenchmarks.Transactions -c Release -- --typed-tcp-comparison --records=200 --iterations=41 --features=none --record-access --auth=password --server-search "--output=$env:TEMP/projected-search.json"
```

The older 10,000-object service comparison used a different environment and an
ordinary TCP repository with reusable indexes. It checked expected results after
the timed database calls. The two sets of measurements cannot establish a
change in standing against another database.
