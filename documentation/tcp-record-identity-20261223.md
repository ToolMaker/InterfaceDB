# Cost of protected TCP record identity checks

23 December 2026 | Release | Windows x64 | .NET 10.0.14 | SegmentCore | MessagePack

**An ID lookup took 0.546 ms before and 0.562 ms with the final checks.** Saving an existing record took 1.747 ms and 1.765 ms, respectively. The largest median increase was 0.566 ms on the exact expression search. The range and prefix searches were faster. One run of each build cannot establish a stable percentage cost or attribute every timing difference to the proof.

The [typed TCP runner](../StorageBenchmarks.Transactions/ProductionGate/TypedTcpComparison.cs) used authenticated TLS on loopback, single-account password login per connection, shared data, host search and durable writes. The baseline used the working tree immediately before the [read-only identity and server verification](tcp-record-access.md#what-protects-a-save) change. All builds used protected record access. These measurements exclude JWT validation, encryption at rest, notifications, maintenance, watchers and telemetry.

## Baseline and final build

Times are milliseconds per operation. The last column is the change in mean managed bytes allocated per call across client, host and test code in the same process. This includes temporary memory and does not measure retained memory, resident memory or file size. Differences use the unrounded samples.

| Operation | Rows | v1 median | v2 median | v1 p95 | v2 p95 | Extra bytes |
|---|---:|---:|---:|---:|---:|---:|
| ID lookup | 1 | 0.546 | 0.562 | 0.604 | 0.682 | +277 |
| Storage key | 1 | 0.746 | 0.761 | 0.834 | 0.965 | +232 |
| Save existing | 1 | 1.747 | 1.765 | 4.941 | 4.816 | +494 |
| Exact predicate | 1 | 7.130 | 7.696 | 10.265 | 11.117 | +38,588 |
| Range | 18 | 4.149 | 4.000 | 5.075 | 4.902 | +8,967 |
| Prefix | 100 | 4.433 | 4.313 | 5.548 | 5.627 | +23,401 |
| Suffix | 1 | 3.659 | 3.784 | 4.489 | 4.840 | +6,807 |
| Contains | 1 | 3.641 | 3.858 | 4.469 | 4.997 | +6,664 |
| Unchanged delta | 0 | 0.544 | 0.547 | 0.617 | 0.623 | +16 |
| One-key delta | 1 | 0.816 | 0.815 | 0.909 | 0.980 | +159 |

## Where memory goes

The proof adds 32 bytes to each protected record on the wire. Updates and deletes return the proof with the edit. The TCP client retains a small binding with the returned object so replacing its envelope cannot retarget a save. The host checks the signed target and retrieves the current record by key inside the authorized scope. Ordinary verification adds no network round trip. Direct DLL access uses the same read-only identity without TCP proof generation or verification.

The first implementation built a temporary stream and writer per operation. The next build computed the same context on demand with bounded scratch space and reused the TCP session's envelope dictionary for detached edits. The final build signs only the rows returned on each search page. Search still constructs candidate views and reserves space for the proof as part of response limits. An exact expression can process many more records than a direct ID lookup.

| Mean allocated bytes per call | Original v1 | First v2 | On-demand context | Final v2 |
|---|---:|---:|---:|---:|
| ID lookup | 29,088 | 30,317 | 29,320 | 29,365 |
| Save existing | 71,228 | 72,675 | 71,672 | 71,723 |
| Exact predicate | 1,000,458 | 1,040,615 | 1,036,311 | 1,039,047 |
| Contains | 892,751 | 900,663 | 899,724 | 899,415 |
| Unchanged delta | 27,672 | 28,696 | 27,688 | 27,688 |

The unchanged delta is a useful control because it returns no objects. Its extra allocation fell from 1,024 bytes to 16 bytes. The larger variation in expression searches includes the work of building projected indexes. The test isolates neither that cost nor the cause of individual latency changes.

## Method and limits

A 128-record smoke check preceded the comparison. Each of the four builds ran once with 200 records, three warm-ups and 41 timed calls per operation, in the order shown above. All verified the initial and final snapshots, returned values, revisions and change deltas. All negotiated connection login and made zero additional password requests during warm ID reads. The timings exclude initial login. The fixed order, short duration and small data set limit conclusions about larger stores, tail latency and remote networks.

[Individual samples, allocation means and build IDs](measurements/tcp-record-identity-20261223.csv)

Use a fresh output path for each build.

```ps1
dotnet run --project StorageBenchmarks.Transactions -c Release -- --typed-tcp-comparison --records=200 --iterations=41 --features=none --record-access --auth=password --server-search --output=record-identity.json
```
