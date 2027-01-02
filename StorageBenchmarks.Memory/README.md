<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB memory and TCP benchmarks

Run these experiments separately from unit tests. The executable is excluded from packaging. Start with 128 synthetic records. For a comparison use one measured pass at 10,000 after the small checks pass. [Recorded results and limits](../documentation/memory-cache-comparison-20261223.md) and the [configuration guide](../documentation/memory-repository.md) explain the differences between modes.

The standard indexed cases keep secondary search indexes in memory with `UsePersistentSearchIndexCatalog = false`. They rebuild from the available records when opened. Treat setup and first search separately from steady-state lookups. `WriteThrough`, `WriteBehind` and the remote synchronization modes apply to the records. Changing the index setting leaves their acknowledgements unchanged.

## Choose a test

| Command | What it exercises |
| --- | --- |
| `local` | The in-process repository, controls, secondary indexes, notifications and SegmentCore delivery. A separate 128-row dataset warms the same path. |
| `native index-restart` | The same typed TCP dataset reopened with an in-memory rebuild and with an encrypted local SegmentCore checkpoint. |
| `native composition` | Production InterfaceDB TCP over Windows loopback, password authentication, a shared dataset, SegmentCore, server searches, manual local-first and remote-first composition. The local copy uses Memory with write-through to SegmentCore. The two manual cases synchronize explicitly to isolate read cost. |
| `native managed` | Production TCP with signed setup, subject isolation, automatic synchronization, the standard managed SegmentCore cache and an active account session. At 128 rows it also measures the same setup without a session. |
| `native peers` | Two independent application instances in one process, each with its own session, root and signed approval. A benchmark-only local provider combines Memory and durable SegmentCore. Each edit goes through the first client's local-first repository. The second waits on its actual subscription before requesting the updated object. |
| `Compare-Tcp.ps1` | Redis, Valkey, Microsoft Garnet and a **test-only RESP2 adapter** over InterfaceDB Memory. Four authenticated TLS sockets, one per worker. Each fixture serves a single disposable dataset. |

The two network experiments answer different questions. The native host requires a durable store. The small RESP adapter isolates cache operations with the same wire commands on every server. It does not implement production InterfaceDB access policies, revision proofs or transport. Never deploy it. No timing case needs a JWT or uses application credentials.

## Planned cache comparison

Include **SQLite Memory** (`:memory:`) in the cache section of future performance reports. Label it as a volatile, in-memory SQL database and state whether calls run locally or through an adapter. Keep file-backed SQLite in the persistent database section.

## Reproduce on Windows

Use PowerShell 7.2 or later, the .NET 10 SDK and a writable `C:\Temp`. The shared-cache comparison also needs Docker Desktop with Linux containers. Run from the repository root. Keep raw reports in a new directory outside the checkout. Each run refuses to overwrite a result file.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_TieredCompilation = '0'
$project = './StorageBenchmarks.Memory'
$app = "$project/bin/Release/net10.0/StorageBenchmarks.Memory.dll"
$results = Join-Path ([Environment]::GetFolderPath('MyDocuments')) ("InterfaceDB-Memory-" + [guid]::NewGuid().ToString('N'))
$rows = 128
dotnet build $project -c Release
foreach ($mode in 'MemoryOnly','WriteBehind','WriteThrough','IndexedMetadataOnly','IndexedStrongObject','IndexedWeakObject','WithSubscribers','Dictionary','MemoryCache','SegmentCore') {
    dotnet $app local $mode $rows "$results/local"
    if ($LASTEXITCODE) { throw "Local case failed for $mode" }
}
foreach ($mode in 'composition','managed','peers') {
    dotnet $app native $mode $rows "$results/$mode"
    if ($LASTEXITCODE) { throw "Native case failed for $mode" }
}
& "$project/Compare-Tcp.ps1" -Records $rows -OutputDirectory "$results/tcp"
```

Use a fresh output directory and `$rows = 10000` for the larger matrix. The recorded two-client diagnostic used 128 rows only. For one component use a single mode, or pass e.g. `-Profiles MemoryOnly,Indexed -Providers InterfaceDB,Redis` to the script. The script pins the four images by digest. If an image is unavailable locally, pull the referenced digest before running. The server has no external network or published port. The client shares its loopback namespace. Temporary certificates, random passwords and fixture storage are private to the test. The script removes its labeled containers and its own generated files on exit. Local scratch lives in unique directories under `C:\Temp\InterfaceDB-MemoryBench`, Docker material under `C:\Temp\InterfaceDB-MemoryTcp`. Diagnostic output contains callback counts only.

## Measure index recovery

After the build and variable setup above, use a fresh output directory for each size.

```powershell
dotnet $app native index-restart 128 "$results/index-128"
if ($LASTEXITCODE) { throw "Index restart smoke check failed" }
dotnet $app native index-restart 10000 "$results/index-10000"
```

This mode exercises [local index checkpoints](../documentation/local-search-indexes.md)
on the server. It seeds records in 200-object batches over typed TCP, verifies five
queries and measures one checkpoint during host shutdown. It warms the restore
path once. It then reopens the same durable records once per measured configuration
with the same TLS endpoint settings, password login, shared access policy and indexes.
Each run uses a new client connection. The password service stays open in the same
process and the OS cache is warm.

Read `index-restart.json` for opening time, login time, the first exact search and
the combined time to first result. `FirstQueryEnumerationPages` counts full-store
scan pages during the query. A successful restore must use zero and check the change
feed. Warm query timings include materializing the returned objects. The runner
compares their fields and keys with the expected result sets outside the timer.
The measured checkpoint and host shutdown time includes disposing the host.
`IndexDirectoryLogicalBytes` includes the index store's supporting files.

## Measure repeat reads and scalar snapshot reuse

Start with the Windows variables and Release build above. Use different output directories for each build. The short runs use 128–512 keys. Keep the native checks small and separate from the common wire comparison.

```powershell
dotnet $app hot all 512 "$results/hot-default"
dotnet $app hot scalar 512 "$results/hot-scalar"
dotnet $app hot controls 512 "$results/hot-controls"
foreach ($mode in 'IndexedScalarStrongObject','IndexedScalarWeakObject','ScalarStrong','ScalarWeak','ObjectDictionary','ObjectMemoryCache') {
    dotnet $app local $mode $rows "$results/local"
}
foreach ($mode in 'composition-scalar','peers-scalar') {
    dotnet $app native $mode 128 "$results/$mode"
}
& "$project/Compare-Tcp.ps1" -UseScalarCache -Profiles MemoryOnly,Indexed,WriteBehind -Records $rows -OutputDirectory "$results/tcp-scalar"
```

Compare `IndexedStrongObject` with `IndexedScalarStrongObject` and the corresponding weak modes. The latter opt in to copying eligible decoded templates. `-UseScalarCache` selects strong retention and scalar reuse on the InterfaceDB test server only. The two object controls keep a private decoded object and return a detached scalar copy. The ordinary controls keep MessagePack bytes. Only the repository modes supply the InterfaceDB envelope and revision behavior.

- `get` visits sampled keys, `get-4` revisits them with four workers and `get-repeat` revisits them with one worker. The first pass may encounter already loaded objects.
- `bulk-get` traverses the dataset in pages of up to 128. `bulk-get-repeat` rereads at most 1,024 objects. For 10,000 records that gives only eight repeat batches.
- `read-sweep` is one call for the whole hot set. Divide its median by the number of keys for amortized time per object. Validation and deliberate edits to returned objects happen outside the timer.
- `WarmRetainedManagedBytes` is a managed heap difference after releasing the read buffers and forcing collection. A weakly held template may disappear. Compare this separately with transient allocations per call.
- `ping` measures 96 authenticated round trips with no repository work. Changes in this control can dominate small changes in server execution time.

The [tuning report](../documentation/memory-cache-tuning-20261223.md) separates the results for the default path, the opt-in path, the production protocol and the benchmark-only adapter.

## Read the JSON

- `AckMs` is elapsed wall time for a phase. Calculate aggregate object throughput as `Objects × 1000 / AckMs` for the common workload. For misses use `Calls`. `P50Us` and `P95Us` are nearest-rank microseconds per call, including all objects in one batch or query. Independent workers use elapsed phase time, never the sum of their latencies.
- `Pending` counts local mutations awaiting delivery when sampled. `FlushMs` includes any subsequent status calls and persistence confirmation. Compare both times. A memory acknowledgement can precede durable storage. `Barrier` documents the command used. The server implementations and storage layouts differ.
- `AllocatedBytes` uses process-wide .NET counters in the common workload. Background work can overlap and the remote client's value excludes the server. Native diagnostics omit this measurement and retain zero as a placeholder. `RetainedManagedBytes` is the managed heap difference after forced collections. Server counters are provider-specific. None of those quantities establishes peak process memory.
- `Verified` is a work counter, not a count of distinct keys. The harness checks all six fields, detects duplicates, verifies updates and deleted keys, and checks full indexed result sets before and after changes. `Recovered` records the final object count after local reopen or a server kill and restart **after** the configured barrier.
- `Build` identifies the loaded InterfaceDB library by a short digest. `Environment` describes the client. The native cases also write JSON-formatted text files with totals for credentials, account checks and/or signed-out denial. No secret material is needed to interpret the results.
- The native setup timer measures initialization, or the initial synchronization in the manual cases. It excludes host creation and provisioning. The peer diagnostic includes one untimed warm edit. Each `peer-visible` interval begins with the original save and ends after the other app receives a change and reads the matching value. Its 12 measured edits are sequential.
- Synthetic objects are prepared before the save timer. Encoding, persistence up to the selected acknowledgement and wire transfer are timed. Reads include materialization. Validation of full result arrays runs after timing. Native per-call timers exclude the assertions. No automatic retry is used by the RESP client.

Memory delivery uses up to 128 records per backing transaction and allows 12,000 queued changes in these trials. Production defaults remain one and 4,096 respectively. The benchmark does not change package defaults. Historical before/after data is retained in the [measurements CSV](../documentation/measurements/memory-cache-20261223.csv). A current source run exercises the current engine.

## Focused verification

Use `Scripts/Test-Changed.ps1 -Paths` for the affected sources or the dedicated fixtures `InterfaceDb.Tests/MemoryRepositoryTests.DeliveryWindows.cs`, `tests/InterfaceDB.Storage.Atlas.Tests/Regression/AtlasCoreProviderTests.MemoryDelivery.cs` and `tests/InterfaceDB.Transport.Repositories.Tests/MemoryCacheCompositionTests.cs`. Benchmark code is separate from test discovery. The NuGet release suites remain unfiltered.
