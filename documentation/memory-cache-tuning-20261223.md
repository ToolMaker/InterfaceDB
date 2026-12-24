# InterfaceDB Memory performance · 23 December 2026

**Recommendation** — Enable `ReuseScalarSnapshots` with `StrongObject` on a frequently read repository of simple, deterministic records when memory permits. Keep the default for one-pass access. Pick `WeakObject` when some repeated decoding after garbage collection is acceptable.

A repeated indexed key read fell from **1.3 µs to 0.6 µs** with strong retention and from **1.4 µs to 0.6 µs** with weak retention. Allocations per repeated read fell from **926 to 184 bytes**. A first lookup with strong retention took **2.2 µs**, previously **2.1 µs**. Redis and Valkey still served a single network read faster. Small timing differences in one pass are inconclusive.

## What changed

The earlier object cache kept a decoded object, yet a hit still decoded the committed bytes to isolate the next caller. Memory can now copy a private template for a single revision. Each reader has a separate editable instance, envelope and copy of any extension metadata. Eligibility is checked per registered implementation. Encoded bytes remain authoritative. Alternate codecs, encryption, complex objects and custom lifecycle behavior keep the regular decoder.

An already loaded catalog can complete a single-key read synchronously. A successful default revision check can reuse a keyed reader and defer allocating conflict details. Custom decisions, conditional writes and stale edits still use the full decision path. Empty field dictionaries and duplicate location strings are avoided where possible. Registration defaults, indexes, write acknowledgement, authorization and delivery policy are unchanged.

```csharp
services.AddMemoryRepository<IOrder>(
    "orders",
    new MemoryRepositoryOptions { ReuseScalarSnapshots = true },
    storagePolicy: StoragePolicy.Default with
    {
        ObjectCacheMode = StorageObjectCacheMode.StrongObject
    });
```

This example creates a memory-only repository. Preserve the delivery, backing stores and limits of an existing registration. Only opt in if every eligible implementation can safely skip rerunning its constructor and field initializers on a cache hit. See the [configuration guide](memory-repository.md#speed-up-repeated-reads-of-simple-objects).

## Indexed repository · 10,000 objects

Cells show **median / p95 microseconds per call**. The last column compares the median with the original build. The middle columns also isolate the switch on the same build. A query returns the indicated number of fully materialized objects. The timing includes decoding or copying the result. Checks on the returned values run separately.

### Strong retention

| Operation | Before | Current, option off | Current, option on | Change vs before |
| --- | ---: | ---: | ---: | ---: |
| First key pass | 2.1 / 4.7 | 1.9 / 4.6 | 2.2 / 6.6 | +5% |
| Same keys again | 1.3 / 3.6 | 1.2 / 3.3 | 0.6 / 0.8 | -54% |
| Page on full traversal | 263.6 / 333.5 | 259.8 / 314.9 | 188.5 / 282.8 | -28% |
| Repeated page | 173.8 / 196.6 | 159 / 193.6 | 74.1 / 128.7 | -57% |
| Exact · 1 | 2.9 / 4.8 | 2.9 / 3.6 | 2.3 / 7.2 | -21% |
| Prefix · 100 | 117.2 / 129.9 | 115.7 / 127.3 | 66.2 / 71.4 | -44% |
| Suffix · 100 | 117.2 / 152.3 | 113.4 / 118.8 | 63.9 / 71.7 | -45% |
| Range · 200 | 227.6 / 255.8 | 227.7 / 236.4 | 124.9 / 150.1 | -45% |
| Equality · 157 | 176.5 / 233.8 | 172.9 / 220.2 | 89.7 / 95.2 | -49% |
| Update one | 4.3 / 5.1 | 3.8 / 4.4 | 3.9 / 6.8 | -9% |

### Weak retention

| Operation | Before | Current, option off | Current, option on | Change vs before |
| --- | ---: | ---: | ---: | ---: |
| First key pass | 2.2 / 4.9 | 2 / 4.7 | 1.6 / 4.5 | -27% |
| Same keys again | 1.4 / 3.6 | 1 / 3.2 | 0.6 / 0.8 | -57% |
| Page on full traversal | 296.9 / 353 | 281.9 / 315.2 | 190.2 / 226 | -36% |
| Repeated page | 174.5 / 197.9 | 167.4 / 188.8 | 68.3 / 80.8 | -61% |
| Exact · 1 | 2.9 / 3.5 | 2.9 / 3.6 | 2.3 / 2.9 | -21% |
| Prefix · 100 | 115.5 / 122.4 | 117.5 / 125.3 | 53.5 / 56.8 | -54% |
| Suffix · 100 | 116.4 / 148.6 | 117.3 / 141.9 | 53.7 / 57.8 | -54% |
| Range · 200 | 231.6 / 236.5 | 230.8 / 236.8 | 104.8 / 108.4 | -55% |
| Equality · 157 | 173.6 / 214.4 | 172.9 / 184.2 | 77.4 / 81.8 | -55% |
| Update one | 4 / 4.8 | 3.9 / 4.5 | 3.9 / 4.5 | -3% |

The first pass samples 1,024 keys. Four workers revisit those keys and then one worker reads them again. The full traversal uses 79 pages of up to 128 objects. The repeated-page measurement has just eight samples and its p95 is the maximum. Searches follow the full traversal and an untimed collection. Their index plans and result sets were checked. A weak cache can shed templates and warm up again during a series.

### Allocation and retention

| Indexed mode | Allocated B / repeat read | Allocated B / update | Retained after reads, MB |
| --- | ---: | ---: | ---: |
| Previous strong | 926 | 1,722 | 22.75 |
| Strong, off | 926 | 1,242 | 21.96 |
| Strong, on | 184 | 1,242 | 21.97 |
| Previous weak | 926 | 1,722 | 16.97 |
| Weak, off | 926 | 1,242 | 16.17 |
| Weak, on | 184 | 1,242 | 16.19 |
| Metadata only | 926 | 1,242 | 15.96 |

The allocation counter includes other managed work in the process. Retained memory is the change in the managed heap after releasing the result buffers and forcing collection, in decimal MB. It excludes unmanaged memory and does not measure peak usage. Strong retention used about **6 MB more** than metadata-only for this dataset. The 80% saving applies to temporary allocations on the repeated-read workload.

## Repeatable working set · 512 objects

Each observation covers a sweep of all 512 keys. The table shows medians across 16 observations, in µs for the entire sweep. The final build includes copying opaque synchronization metadata. In this synthetic data the metadata is empty.

| Indexed retention | Before | Tuned, option off | Final, option on | Change vs before | Final ns / key |
| --- | ---: | ---: | ---: | ---: | ---: |
| MetadataOnly | 605.1 | 574.7 | 583.9 | -4% | 1,140 |
| StrongObject | 508.5 | 489.7 | 167.2 | -67% | 327 |
| WeakObject | 500.5 | 488.6 | 169.6 | -66% | 331 |

The final strong-cache sweep of 512 updates took 1,879.2 µs versus 1,962.3 µs before. Allocations per update dropped from 1,715 to 1,235 bytes. Most of the improvement was in reads.

## How close to a plain cache?

The first four numeric columns use the unindexed 10,000-object run. The last column is the amortized time per key from a separate 512-key sweep on the final build. Dividing one timed sweep across its keys avoids overinterpreting the coarse single-call clock.

| Unindexed store | First pass µs | Repeat µs | Repeat B / read | Repeated page µs | Hot ns / key |
| --- | ---: | ---: | ---: | ---: | ---: |
| iDB metadata | 1.2 | 1.2 | 923 | 140.8 | 905 |
| iDB strong, on | 1.6 | 0.6 | 184 | 68.6 | 346 |
| iDB weak, on | 1.6 | 0.6 | 184 | 70.4 | 339 |
| ConcurrentDictionary, bytes | 0.5 | 0.5 | 482 | 76.2 | 491 |
| .NET MemoryCache, bytes | 0.6 | 0.7 | 482 | 85.2 | 422 |
| ConcurrentDictionary, objects | 0.2 | 0.3 | 64 | 15.5 | 92 |
| .NET MemoryCache, objects | 0.2 | 0.3 | 64 | 27.3 | 131 |

Memory beat both byte-backed controls in the 512-key sweep. The two decoded-object controls remained faster. They store a private copy and return a detached object without repository identity, revisions, indexes or notifications. Each result includes the same six data fields. The timings also reflect differences in lookup and storage mechanics. Neither control is a drop-in repository replacement.

### Ordinary settings and subscribers

No scalar optimization was enabled in these 10,000-object cases. Times are µs per call. The full traversal and single subscriber update both regressed in this run. The timings give no basis for a blanket speedup claim.

| Operation | Previous p50 / p95 | Current p50 / p95 | B / object before | B / object now |
| --- | ---: | ---: | ---: | ---: |
| Repeated single read | 1.2 / 1.8 | 1.2 / 4 | 923 | 923 |
| Page on full traversal | 133.9 / 163.2 | 158.9 / 185.9 | 931 | 931 |
| Insert one | 2.7 / 5.9 | 2.5 / 5 | 1,606 | 1,245 |
| Update one | 3 / 3.7 | 2.7 / 3.5 | 1,519 | 1,039 |
| Update one batch | 307.5 / 317 | 279.6 / 293.2 | 1,429 | 949 |
| Update with subscribers | 7.5 / 8.9 | 8 / 9.1 | 9,255 | 8,754 |
| Batch with subscribers | 512.3 / 2,735.5 | 473.4 / 2,312.7 | 6,567 | 6,012 |

The application subscriber case checked 19,616 notifications. Its implementation and the write-through and write-behind comparisons still use the ordinary object policy.

### Local delivery to SegmentCore

Both runs used a maximum batch size of 128 for delivery. Bulk inserts contain 8,976 objects across 71 calls. Times below cover the whole bulk phase in milliseconds.

| Memory mode | Replies ms | Pending at sample | Extra wait ms | Total ms | Recovered |
| --- | ---: | ---: | ---: | ---: | ---: |
| WriteThrough | 365.01 | 0 | 0.01 | 365.02 | 9,872 |
| WriteBehind | 23.93 | 8,464 | 314.39 | 338.31 | 9,872 |

Write-behind moved the wait off the caller's immediate path. The queued work still had to finish. After 128 deletes and a completed flush, both stores reopened with 9,872 verified records.

## Shared cache over TCP · 10,000 objects

All clients used authenticated TLS on Linux loopback with the same RESP2 commands, four established connections and no pipelining. InterfaceDB used a **benchmark-only adapter** over the real Memory repository with strong retention and scalar reuse. This measures a common cache protocol. The native InterfaceDB protocol is checked separately below. Redis 8.12.2, Valkey 9.2.2 and Garnet 2.2.15 ran in isolated containers. The client timings include encoding each write and producing an independent application object on each hit.

### Memory only

| Provider | PING µs | Repeat GET p50 / p95 µs | Page µs | Single update µs | 4 readers, objects/s |
| --- | ---: | ---: | ---: | ---: | ---: |
| InterfaceDB | 218.5 | 240.6 / 278.4 | 713.5 | 264.9 | 28,506 |
| Redis | 130.5 | 134 / 154.1 | 338.9 | 134.2 | 23,137 |
| Valkey | 130.9 | 135.1 / 161 | 344.4 | 133.6 | 23,247 |
| Garnet | 229.7 | 224.1 / 266.2 | 409.2 | 220.2 | 28,031 |

Redis and Valkey led on one connection and on batches. Four readers closed the throughput gap in this single pass. The small difference between InterfaceDB and Garnet is inconclusive.

| InterfaceDB adapter | Before µs | After µs | Median change |
| --- | ---: | ---: | ---: |
| PING | 259.5 | 218.5 | -16% |
| Repeated GET | 285.5 | 240.6 | -16% |
| Page on full traversal | 676.3 | 713.5 | +6% |
| Repeated page | 650.9 | 648.9 | -0.3% |
| Bulk update | 1,072.3 | 921.6 | -14% |

The control round trip fell almost as much as the GET. These two runs also differ in object retention. They cannot isolate a network win from the cache change. A page on full traversal got slower. The most useful next measurement is a split of time spent waiting on the socket, reading and writing TLS frames, processing object batches and running the repository. Keep both one-reader and concurrent trials before changing transport scheduling.

### Indexed JSON searches

Only InterfaceDB and Redis ran this matched search workload. Both used the same test fields with indexes and returned full objects. Timings below are p50 / p95 in microseconds. Even where InterfaceDB led in this setup, these measurements apply to this adapter and these queries.

| Search | Matches | Calls | InterfaceDB | Redis |
| --- | ---: | ---: | ---: | ---: |
| Exact ID | 1 | 64 | 293.8 / 343.4 | 319.4 / 579.2 |
| Numeric range | 200 | 20 | 1,302 / 1,394.2 | 1,318 / 1,442 |
| Prefix | 100 | 40 | 744.3 / 832.7 | 815.5 / 928.9 |
| Suffix | 100 | 40 | 749.9 / 794.8 | 814.5 / 881.6 |
| Team equality | 157 | 26 | 990.4 / 1,031.1 | 995.1 / 1,065.5 |

### Write-behind and restart

| Provider | Bulk replies ms | Extra wait ms | Total ms | Restart verified |
| --- | ---: | ---: | ---: | ---: |
| InterfaceDB | 76.95 | 550.1 | 627.06 | 9,872 |
| Redis | 31.18 | 974.67 | 1,005.85 | 9,872 |
| Valkey | 29.56 | 0.33 | 29.89 | 9,872 |
| Garnet | 69.1 | 2.76 | 71.86 | 9,872 |

The harness observed 8,208 pending InterfaceDB changes after bulk replies. It called `FlushAsync` and checked backlog, used local `WAITAOF` on each Redis and Valkey connection and used `COMMITAOF` for Garnet. Each kill and restart took place after the corresponding barrier and the final deletes. Successful recovery here establishes neither identical durability policies nor power-loss protection.

## Native InterfaceDB check · 128 objects

Two separate local-first clients used signed setup, independent sessions and storage roots, Memory backed by durable SegmentCore and a real subscription. Both configurations observed all 12 measured updates. During the 24 local reads each recorded 72 account checks and zero password callbacks. Logging out denied access to that client while the other session continued working.

| Operation | Samples | Ordinary p50 | Strong with reuse p50 |
| --- | ---: | ---: | ---: |
| Local key read | 24 | 14.4 µs | 12.9 µs |
| Save on first client | 12 | 3.252 ms | 3.275 ms |
| Save to visibility on second client | 12 | 40.41 ms | 39.975 ms |

This is a functional check with few samples. The ordinary signed session still performs account checks, and the overall propagation time barely changed. A separate manual local-first and remote-first check on the final build verified synchronized records with extension metadata. Its three composed reads per mode each invoked the credential callback. Those online calls took tens of milliseconds, so the sub-microsecond local copy cost cannot predict their end-to-end latency.

## Verification and reproducibility

**One comparison pass per 10,000-object configuration.** Small fixtures were checked first. These are measurements on one machine. Per-call percentiles within one pass do not establish repeatability across runs. The sub-microsecond single-call results are quantized, and the sweeps give a more stable comparison. This exercise did not run a full release suite, change the package version or publish a package.

| Build | Scope |
| --- | --- |
| `275D24DA948F16A5` | Previous library captured from the working tree before this tuning pass |
| `66381507A8820EDB` | Tuned library used in the 10,000-object comparison |
| `D414ECAE27EF740C` | Follow-up allowing the fast path to copy synchronized envelope metadata safely. Checked with the 512-object sweeps, 128-object native cases and focused tests |

The identifiers are SHA-256 prefixes of the loaded `Idb.Libraries.dll`. Of the 29 compared DLLs in the main before/after pair, only this library differed. Both ran the same benchmark assembly (`9B7180158F5A68FD`). The 10,000-object cases had no synchronization metadata and were not repeated after the follow-up. Windows 10.0.19045 used .NET 10.0.14 in Release with tiered compilation disabled. The loopback cache clients used Ubuntu 24.04 and .NET 10.0.12.

- The change-based selector ran 447 focused tests. All passed. The metadata follow-up ran 205 relevant tests, all passing. The sets overlap. All 13 dedicated cache cases passed, including isolation between callers, notification edits, weak references, encryption, custom decoders and revision checks. The selector also verified 156 routing rules and project inventories.
- An earlier exploratory 512-key trial with the original library tried [.NET inline socket completions](https://learn.microsoft.com/en-us/dotnet/core/runtime-config/networking#socket-inline-completions). The median single-reader GET fell from 259.5 to 209.9 µs, while the four-reader median rose from 146.6 to 167.5 µs. The setting stayed unchanged. These short runs predate the extra PING and repeat-read controls.
- [Reproduction steps](../StorageBenchmarks.Memory/README.md#measure-repeat-reads-and-scalar-snapshot-reuse) explain the synthetic workload. [Measurements CSV](measurements/memory-cache-tuning-20261223.csv) contains the samples summarized by operation. The build identifier for a remote test identifies the InterfaceDB library loaded by the harness. The provider version identifies the external server. Native diagnostics omit allocation measurements.
