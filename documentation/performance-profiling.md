<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB Performance Profiling

This document defines the current profiling workflow for finding InterfaceDB bottlenecks before making more performance changes.

For [indexed TCP work](tcp-comparison-20261224.md), measure a complete object from request through materialization. Separate TLS and admission, index build or restore, candidate selection, payload reads, client decoding and residual filtering. Pair a warm search with the first search after a batch edit. Keep the same projection, security settings and result IDs. Record [checkpoint events](telemetry.md#measuring-index-behavior) separately from durable writes.

## Time and space complexity

Record both for the same operation and input size. **Time complexity** describes how the work grows. **Auxiliary space complexity** describes how much extra memory must be live at once. State whether the estimate includes the returned objects or a retained index. For a pipeline, count work across all stages and use the largest simultaneously live set for peak space.

Keep four measurements separate.

| Measure | What to record |
| --- | --- |
| Elapsed time | Median and slow calls for a complete result or a confirmed commit. Include the number of samples. |
| Allocation | Total managed bytes allocated per operation, with the measured process or thread identified. A buffer may be allocated and released many times. |
| Live memory | Peak extra live bytes during the operation and memory still held by caches afterward. Record the baseline and cache state. |
| Bytes processed | Journal bytes verified, storage reads and protocol frame bytes as separate counters. Each answers a different question. |

### Examples from the current engine

These bounds isolate stages. They assume bounded field paths, keys and scalar comparisons, and expected constant-time hash lookups. The [paired measurements](performance-results.md#planner-journal-and-tcp-search) give observed times and allocation counts. Peak live memory was not measured in those runs.

| Stage | Time complexity | Extra space |
| --- | --- | --- |
| [Group range conditions](query-planning.md#planning-an-and) | For `T` conditions, expected `O(T)` to group and bind using the provider's order. Sorting `A` candidate paths adds `O(A log A)`. | `O(T)` for syntax groups and per-call planning state. The groups can be reused while the expression lives. Candidate keys and results are separate. |
| [Verify a segmented Titan journal](tcp-repository.md#what-gets-verified-on-each-read) | After record lookup, a valid base proof costs `O(1)`. For tail threshold `T`, batch size `B` and retention `R`, a warm append processes `O(T + B)` journal entries. Rollover or eviction can require `O(R + B)`. | A proof uses `O(1)` state. Tracking page residency uses up to `O(P)` markers across `P` cached pages. A cold decode can hold `O(R)` entries. The proof does not pin the base pages. |
| [Track editable results](unchanged-saves.md#where-the-tracker-lives) | For `r` new results with a fixed model, expect `O(r)` attachment work and allocations. Generated and eligible envelope bindings avoid per-result shared-table writes. Fallback models can require `O(r)` shared-table writes. | `O(r)` bindings for live results. For `p` observed scalar fields, a baseline can also retain `O(rp)` values. Snapshots and custom trackers can cost more. |
| [Build temporary word postings](storage-text-search.md#temporary-indexes-after-host-filtering) | With no prefix on the field, indexing scans up to `C` text characters and adds `M` distinct matching document and word pairs in expected `O(C + M)` time after query parsing. | For `Q` requested words, `O(Q + M)` references plus the current normalized document. The snapshot also holds the authorized rows. A prefix needs the field's full vocabulary and postings. |

On providers that keep their range ordering private, estimate work can still grow with the product of lower and upper bound counts per field. A single-record history can rewrite `O(R + B)` entries on each append. Only a segmented feed can amortize the base rewrite. With a stable feed, a fixed batch size and no eviction, spreading a base rewrite over roughly `T/B` appends gives `O(T + B + RB/T)` amortized journal work. These bounds exclude the wait for a durable flush.

To compare two builds, keep the data, access policy, cache state, query and durability settings fixed. Alternate the order of the builds. Verify the same records, order where guaranteed and committed revisions before comparing time. Separate a fresh expression from a reused one, a cold journal from a resident base, and a selective TCP filter from a broad one.

## Checking commit settings

Use [the storage settings](configuration.md#choosing-when-a-save-returns) to
test four combinations. Hold the workload, workers, hardware, process
boundaries, memory limits, authentication, batching and indexes constant.
Change only the physical write path or only the acknowledgement in each pair.

| What to check | How to interpret the result |
| --- | --- |
| `IStorageCommitDiagnostics.CommitInfo` | Record the requested path, selected barrier, volume, reason and whether a direct writer opened. An absent field from a custom provider is unknown. |
| `InterfaceDB-Storage-Selection` | `Selection` identifies the policy. `Routing` reports requested path and handle status. `DirectWrite` reports direct bytes and buffered edge bytes on a submission using that writer. A handle can open without carrying any full pages. |
| Completed writes | Report operation latency and throughput up to acknowledgement. Record the final flush separately and include it in a second end-to-end rate. Drain any application queue first. |
| Correctness | Verify expected rows, updates and deletes after a clean reopen. Test injected flush failures and interrupted operations apart from timing runs. A process restart cannot establish power-loss behavior. |

Keep the default durable results separate from early acknowledgements.
A direct request that fell back to buffered I/O belongs with the actual path.
If a provider offers no equivalent setting, label that case unavailable.
A client-side flush added by a test harness is a control and can introduce
work beyond the engine's native commit. Document it separately.

For `b` bytes and a fixed page size, direct staging takes `O(b)` time and one
reusable bounded buffer per active writer. The built-in staging window is
64 KiB plus up to 4,095 bytes of alignment space. Titan and Orion need one
pending flag per file. SegmentCore uses a fixed stripe mask for single writes.
Atlas records each changed group once between confirmations. The set adds
`O(g)` references for `g` groups, with list capacity retained for reuse.
Device waits are additional to the CPU and space bounds.

## Why Trace Instead Of Guessing

The benchmark results show that InterfaceDB file storage is competitive enough to continue, but the remaining write gap is not obviously caused by one thing. The write path includes:

- envelope creation;
- storage identity resolution;
- MessagePack envelope serialization;
- optional encryption;
- sidecar write coordination;
- file open/write/replace behavior;
- envelope cache updates;
- optional search index updates;
- lifecycle notifications and file watcher reconciliation.

`dotnet-trace` lets us see where CPU time and allocations are actually spent before changing code.

## Install Tooling

Install the tracing tool once:

```powershell
dotnet tool install --global dotnet-trace
```

Optional viewers:

- Visual Studio can open `.nettrace` files.
- PerfView can open `.nettrace` files and is useful for CPU stacks and allocation analysis.

## Direct Profiling Targets

`StorageBenchmarks.Transactions` includes direct profiling targets. These are not BenchmarkDotNet measurements. They run the same workload shape directly so `dotnet-trace` captures the hot process instead of the BenchmarkDotNet launcher.

Supported targets:

```text
filesystem-store
filesystem-indexed-store
filesystem-indexed-query
filesystem-indexed-query-hot
filesystem-selective-indexed-query
filesystem-selective-indexed-query-hot
```

Run one without tracing first to verify setup:

```powershell
dotnet run -c Release --project StorageBenchmarks.Transactions -- --profile filesystem-store
```

For cleaner traces, build once and trace the compiled DLL directly. This avoids capturing `dotnet run` and MSBuild launcher activity:

```powershell
dotnet build .\StorageBenchmarks.Transactions -c Release
```

## CPU Trace

Collect a CPU sampling trace for the non-indexed file write path.

`dotnet-trace` 9 defaults to `dotnet-common` plus `dotnet-sampled-thread-time` when no profile or providers are supplied. That default is the CPU sampling trace we want here.

```powershell
dotnet-trace collect `
  --output TestResults\interface-db-filesystem-store.nettrace `
  -- dotnet .\StorageBenchmarks.Transactions\bin\Release\net10.0\StorageBenchmarks.Transactions.dll --profile filesystem-store
```

Collect the indexed write path:

```powershell
dotnet-trace collect `
  --output TestResults\interface-db-filesystem-indexed-store.nettrace `
  -- dotnet .\StorageBenchmarks.Transactions\bin\Release\net10.0\StorageBenchmarks.Transactions.dll --profile filesystem-indexed-store
```

Collect the selective indexed query path:

```powershell
dotnet-trace collect `
  --output TestResults\interface-db-selective-indexed-query.nettrace `
  -- dotnet .\StorageBenchmarks.Transactions\bin\Release\net10.0\StorageBenchmarks.Transactions.dll --profile filesystem-selective-indexed-query
```

The normal query targets include setup, which writes and indexes 50k objects before running the query batch. For query-specific profiling, use the hot target so setup is amortized and the query path dominates the trace:

```powershell
dotnet-trace collect `
  --output TestResults\interface-db-selective-indexed-query-hot.nettrace `
  -- dotnet .\StorageBenchmarks.Transactions\bin\Release\net10.0\StorageBenchmarks.Transactions.dll --profile filesystem-selective-indexed-query-hot
```

## Allocation Trace

Use the GC verbose profile when the question is allocation pressure:

```powershell
dotnet-trace collect `
  --profile gc-verbose `
  --output TestResults\interface-db-filesystem-indexed-store-gc.nettrace `
  -- dotnet .\StorageBenchmarks.Transactions\bin\Release\net10.0\StorageBenchmarks.Transactions.dll --profile filesystem-indexed-store
```

Convert a trace to Speedscope flame graph format:

```powershell
dotnet-trace convert .\TestResults\interface-db-filesystem-store.nettrace --format Speedscope
```

## What To Inspect

For write traces, inspect whether time is concentrated in:

- `FileObjectWriter<TContract>` and file stream operations;
- `CoalescingFileWriteCoordinator<TContract>`;
- `BinaryObjectSerializer<TContract>` or MessagePack internals;
- `EncryptingObjectSerializer<TContract>`;
- `EnvelopeLifecycle<TContract>`;
- `SearchIndexManager<TContract>` / `SearchIndexStore<TContract>`;
- notification dispatch or file watcher reconciliation;
- `Directory.CreateDirectory`, `File.Move`, `File.Replace`, or metadata-heavy filesystem calls.

For indexed query traces, inspect:

- `SearchIndexStore<TContract>.TryEvaluate`;
- expression compilation and fallback predicate evaluation;
- envelope materialization through `GetPhysicalAsync`;
- object/envelope cache lookup cost;
- allocations caused by `HashSet<string>` candidate sets.

## Expected Next Decisions

The trace should tell us which direction is worth pursuing:

| Finding | Likely Action |
|-------- |-------------- |
| File I/O dominates | Remove proven redundant barriers, then move structural gains to another provider. |
| Serialization dominates | Keep `IObjectSerializer<TContract>` stable and consider optional serializer providers later. |
| Index update allocation dominates | Optimize `SearchIndexStore<TContract>` value tracking and candidate set handling. |
| Expression planning dominates | Profile and tune the cost-aware query-plan layer, expression-shape compilation cache, and candidate materialization. |
| Notifications/watchers dominate | Batch or suppress internal notification paths during bulk save where safe. |

## Current Architecture Boundary

Performance work should preserve the public repository surface:

```text
IRepository<TContract>
  -> IIndexManager<TContract>
    -> IEnvelopeRepository<TContract>
      -> IReaderAndWriter<TContract>
        -> IObjectSerializer<TContract>
        -> IFileWriteCoordinator / IStorageWriteLock
```

This is the reason native or alternative engines remain possible later. The high-level API can stay C# and interface-first while lower layers are swapped for:

- a different serializer;
- a persistent index engine;
- a SQL/document/object-store envelope provider;
- a memory-mapped or native storage provider.

The current recommendation is to profile first, then optimize the layer that actually shows up in the trace.

## Initial Trace Observations

The first clean direct-DLL traces were collected for:

- `filesystem-store`
- `filesystem-indexed-store`
- `filesystem-selective-indexed-query`
- `filesystem-selective-indexed-query-hot`

Both traces show the same broad shape: write time is dominated by file-system and async IO coordination rather than MessagePack serialization.

Important sampled hotspots:

- `File.OpenHandle`
- `SafeFileHandle.CreateFile`
- `Interop.Kernel32.CreateFilePrivate`
- `RandomAccess.WriteAsync`
- IO completion polling
- handle release/close
- `File.Exists`
- thread-pool waits around the asynchronous write workload

In the non-indexed write trace, `MessagePackSerializer.Serialize` was only a small sampled contributor. The indexed write trace still showed file IO and async coordination as the dominant cost, which means the current search index update path is not the primary write bottleneck in this workload.

The first selective indexed query trace was dominated by setup rather than querying because the target creates and indexes 50k records before running the fast query batch. Use `filesystem-selective-indexed-query-hot` when the purpose is to inspect the query path itself.

The hot selective indexed query trace confirms that the query path is small compared with the file-write setup path. The visible query-specific costs are:

- `FileSystem_SearchIndexSelectiveQueryBatch`;
- expression compilation through `Expression.Compile`;
- index expression evaluation through `SearchIndexStore<TContract>.TryEvaluateNode`;
- candidate search/merge operations.

This suggests a possible future micro-optimization: cache or avoid compiled predicate validation for expressions that are fully satisfied by supported indexes. That should be handled carefully because the current validation step is a safety net against stale or incorrectly planned index results.

The first provider-level pass removed redundant ephemeral-lock persistence and an overlapping proposal flush. Durable p50 improved from 15.299 ms to 5.626 ms in the local quick gate while recovery and cross-process tests remained green. See [InterfaceDB And SQLite Performance Diagnosis](interfacedb-sqlite-performance-diagnosis.md).

Current conclusion: serializer replacement and IL tricks are not the next write priority. The remaining large write gain requires changing the physical lifecycle—most plausibly an append-only provider—while the existing provider stays focused on reliable, independently inspectable object files.

Raw `.nettrace` and SpeedScope captures are generated evidence and are intentionally ignored. Record commands, runtime, environment, and reviewed conclusions in documentation rather than committing large machine-specific traces.
