# Managed engine split validation

21 December 2026 · .NET 10 Release · [Module guide and upgrade notes](engine-modules.md)

The managed repository API still opens the existing File, SegmentCore and Atlas formats. The log providers now install independently. Restore matching packages and republish the application so it carries the new dependencies. Applications that used SegmentCore through Atlas need an explicit `InterfaceDB.Storage.SegmentCore` reference.

## What was verified

- The Windows solution and the Linux test dependency graph built with SDK 10.0.403, with no warnings or errors. The Linux run used an unprivileged Ubuntu process under WSL, a private tmpfs and eight logical processors exposed to .NET.
- The separate [Studio MAUI Blazor app](../apps/InterfaceDB.Studio.Maui/InterfaceDB.Studio.Maui.csproj) built in Release for Windows and Android with no warnings or errors. The Windows dependency manifest and both the arm64-v8a and x86_64 assembly stores in the APK contained the five new modules, the managed library and both log providers. Device execution remains unverified.
- The SDK assembly compatibility check compared all 13 original library assemblies with their replacements. It reported no public API breaks. A precompiled relationship sample used the refactored libraries and an updated dependency manifest. Its customer update and deletion changed the live relationship while preserving the saved invoice and revision.
- A second application compiled against the original libraries wrote eight records per durable provider. The other build reopened the store, found and edited each record, verified increasing revisions and rejected a stale update. The first build then reopened and checked every key, revision and value. Both directions passed with plain records and with envelope encryption plus a protected integer field. Each run observed eight creates, eight changes and no replays on verification. These were synthetic stores and temporary keys.
- The [standalone reader example](engine-modules.md#a-read-only-storage-component) compiled with only `InterfaceDB.Storage.Abstractions` in its NuGet graph. It passed checks for case-sensitive keys, missing and empty records, input and output ownership and cancellation.
- Separate local NuGet consumers used just the base package, just SegmentCore, or just Atlas, plus Microsoft DI. The base consumer used the same contract in separate Memory and File repositories. The log consumers exercised the keyed window reader from the guide. None required TCP or authentication. Each log application ran without the other log assembly.
- All 18 local packages passed the MIT, contents and dependency checks. A clean consumer restored the exact local packages and ran the relationship sample. Each packed DLL matched the Release output. A separate local networking feed including transport contained all 14 of its required packages at coordinated versions. The coordinated package version stayed at `1.0.0-preview.20` for validation. These packages were built locally. This validation did not publish a release.
- All 50 Windows integration checks passed. The offline maintenance demo converted and reopened encrypted records with all three durable providers. SegmentCore stores created using preview.2 and preview.20 each reopened and restored with two records at checkpoint generation 3. The quick production pilot exercised atomic changes, checkpoints, compaction, reopening, online backup and restore with 2,100 final records.
- A separate check enabled encryption, repository notifications and storage events on both builds. All six provider and serializer combinations passed the same 2,000-record workload and four opens. Each produced 2,001 creates, 101 changes and 101 deletes including warm-up. Event checksums matched the fixture. This run checked correctness only.

### Corrections found during validation

1. A custom property index could estimate a query, then decline to execute it. The initial exact-match probe returned null for an existing row. The planner now propagates the unavailable result so the repository can evaluate the predicate. The [regression](../InterfaceDb.Tests/MemoryRepositoryTests.EngineModules.cs) covers exact matches, bounded ranges and an OR whose other branch can use the index.
2. A Windows File replacement could fail when a reader held the old file open. This also reproduced with the original build. The built-in file service now lets readers of the affected path drain and retries only a refused staged rename, with a bounded wait. A two-reader check completed 600 replacements across three runs. [Tests](../InterfaceDb.Tests/DirectoryPublicationBoundaryTests.cs) cover cancellation, persistent denial and create-only behavior. External readers can still block replacement.
3. SegmentCore restore could surface cancellation when its own time limit elapsed. It now reports a timeout for its own deadline and preserves caller cancellation. The [restore tests](../InterfaceDB.Storage.SegmentCore.Tests/SegmentCoreStoreTests.cs) cover both outcomes.

## Test suites

Both platforms ran [the same 14 test projects](../Scripts/TestProjects.json) in Release. No failures were reported. Each skipped case was matched by project and test name to a passing result on the other platform. Each platform discovered 2,359 cases. Count each case once across platforms.

| Suite | Windows passed | Windows skipped | Linux passed | Linux skipped |
| --- | ---: | ---: | ---: | ---: |
| Core and providers | 599 | 12 | 606 | 5 |
| Analyzers | 31 | 0 | 31 | 0 |
| SegmentCore | 247 | 2 | 249 | 0 |
| Authentication | 90 | 0 | 90 | 0 |
| Transport | 380 | 0 | 380 | 0 |
| Repositories | 49 | 0 | 49 | 0 |
| Conflict resolution | 30 | 0 | 30 | 0 |
| Storage migrations | 95 | 1 | 96 | 0 |
| Atlas | 198 | 0 | 198 | 0 |
| Remote repositories | 435 | 0 | 433 | 2 |
| Protobuf | 54 | 0 | 54 | 0 |
| Studio | 48 | 0 | 48 | 0 |
| Networking | 65 | 0 | 65 | 0 |
| Dynamic servers | 23 | 0 | 23 | 0 |
| **Total** | **2,344** | **15** | **2,352** | **7** |

Windows skipped tests for Unix permissions, links and case-sensitive paths. Linux skipped five Windows filesystem cases and two retry tests requiring enforced file sharing.

The evidence covers local synthetic stores, operating-system behavior and process-level recovery in the tested environments. Physical power loss, mobile devices, a deployed identity server, live application data and a native engine are outside this run.

## Performance

The baseline was the local working tree before this split, including pending application changes, based on `1e147c88efee`. A clean checkout of that commit alone is a different baseline. The refactored build includes the three corrections above. The measurement code changed to capture the five additional assembly hashes. Both builds used the same repository operations and fixture.

[All 150 workload rows](engine-modules-measurements.csv) · [12 rows from the Atlas follow-up](engine-modules-atlas-checks.csv) · [Comparison runner](../StorageBenchmarks.Transactions/ProductionGate/RepositorySqlComparison.cs)

The table gives milliseconds per call, using the median of six process-level p50s. Negative percentages mean lower latency. Each column compares the same serializer across builds. The 200-record figures are per batch. Point reads and searches return complete objects.

| Store | Operation | MessagePack before → after | Protobuf before → after |
| --- | --- | ---: | ---: |
| SegmentCore (10,000) | Save 200 | 4.21040 → 4.08290 (-3.03%) | 4.07725 → 3.80490 (-6.68%) |
| SegmentCore (10,000) | Reopen | 469.67135 → 469.94895 (+0.06%) | 293.52475 → 294.10360 (+0.20%) |
| SegmentCore (10,000) | Read one by key | 0.00350 → 0.00350 (+0.00%) | 0.00395 → 0.00400 (+1.27%) |
| SegmentCore (10,000) | Range, 948 rows | 1.04790 → 1.03060 (-1.65%) | 1.04690 → 0.99525 (-4.93%) |
| SegmentCore (10,000) | Combined filter, 3,251 rows | 3.28105 → 3.19385 (-2.66%) | 3.20870 → 3.11185 (-3.02%) |
| SegmentCore (10,000) | Default prefix, 1,000 rows | 1.39255 → 1.35625 (-2.61%) | 1.38520 → 1.25640 (-9.30%) |
| SegmentCore (10,000) | Update one | 0.22360 → 0.22040 (-1.43%) | 0.22595 → 0.22200 (-1.75%) |
| SegmentCore (10,000) | Delete one | 0.19895 → 0.19005 (-4.47%) | 0.20025 → 0.19200 (-4.12%) |
| Atlas (10,000) | Save 200 | 3.53810 → 3.10950 (-12.11%) | 2.26580 → 1.96105 (-13.45%) |
| Atlas (10,000) | Reopen | 325.59960 → 347.40380 (+6.70%) | 201.40365 → 208.69210 (+3.62%) |
| Atlas (10,000) | Read one by key | 0.00330 → 0.00330 (+0.00%) | 0.00370 → 0.00370 (+0.00%) |
| Atlas (10,000) | Range, 948 rows | 1.67465 → 1.65255 (-1.32%) | 1.44615 → 1.41685 (-2.03%) |
| Atlas (10,000) | Combined filter, 3,251 rows | 3.97040 → 4.08585 (+2.91%) | 3.80965 → 3.73105 (-2.06%) |
| Atlas (10,000) | Default prefix, 1,000 rows | 1.31160 → 1.47345 (+12.34%) | 1.44365 → 1.42215 (-1.49%) |
| Atlas (10,000) | Update one | 0.20105 → 0.19415 (-3.43%) | 0.19475 → 0.18800 (-3.47%) |
| Atlas (10,000) | Delete one | 0.19200 → 0.18380 (-4.27%) | 0.18430 → 0.17725 (-3.83%) |
| File (2,000) | Save 200 | 292.98950 → 290.10410 (-0.98%) | 345.94850 → 351.28070 (+1.54%) |
| File (2,000) | Reopen | 229.92445 → 227.15175 (-1.21%) | 189.28495 → 190.03890 (+0.40%) |
| File (2,000) | Read one by key | 0.08110 → 0.08135 (+0.31%) | 0.07175 → 0.07065 (-1.53%) |
| File (2,000) | Range, 186 rows | 3.85555 → 3.97135 (+3.00%) | 3.51000 → 3.62200 (+3.19%) |
| File (2,000) | Combined filter, 648 rows | 13.56900 → 13.45230 (-0.86%) | 12.32445 → 12.60715 (+2.29%) |
| File (2,000) | Default prefix, 1,000 rows | 20.85275 → 20.86765 (+0.07%) | 19.48790 → 19.51125 (+0.12%) |
| File (2,000) | Update one | 5.29425 → 5.34305 (+0.92%) | 5.34900 → 5.36365 (+0.27%) |
| File (2,000) | Delete one | 1.72115 → 1.74110 (+1.16%) | 1.75155 → 1.73610 (-0.88%) |

### What changed in these runs

- **Durable writes.** At 10,000 records, the Atlas median time for a batch of 200 fell by 12.1% with MessagePack and 13.45% with Protobuf. Both were faster in all six pairs. SegmentCore medians fell 3.0% and 6.7%, respectively. Tail behavior differed. The median of the SegmentCore MessagePack batch p95s rose from 22.84 to 25.17 ms. The equivalent Atlas p95 went from 18.21 to 18.40 ms.
- **Point and broad reads.** Known-key reads on both log stores stayed within 0.05 microseconds at 10,000 records. Their measured managed allocation per call was unchanged at 752 bytes for MessagePack and 648 bytes for Protobuf. The 948-row range medians fell by 1.3% to 4.9%. Three of the four 3,251-row combinations were faster by median. Atlas MessagePack was 2.9% slower.
- **Atlas startup.** Reopening after the seed was slower in all six mixed MessagePack pairs at 10,000 records, rising from 325.60 to 347.40 ms. The Protobuf median rose from 201.40 to 208.69 ms. Each process takes only one of these measurements. In the dedicated MessagePack runs with Atlas first, the reopen difference narrowed to 1.4%. Startup is worth profiling separately from query execution.
- **Atlas string searches.** In the 10,000-record mixed run, the default MessagePack prefix search rose from 1.3116 to 1.4735 ms, slower in five of six pairs. In a separate Atlas process with a longer warm-up it went from 1.2767 to 1.2813 ms. The default search filters indexed text with current-culture semantics and rechecks materialized candidates. Explicit ordinal prefix uses a different index plan. Those plans were the same across builds. The evidence does not isolate a cause for the difference.
- **Smaller workloads.** At 2,000 records Atlas MessagePack `Contains` rose from 47.45 to 60.85 microseconds, and ordinal suffix from 34.75 to 44.20 microseconds. With Atlas running alone, `Contains` went from 43.40 to 42.00 and ordinal suffix from 28.35 to 28.50 microseconds. File known-key reads added about 24 managed bytes per call for both serializers. File range medians rose about 3%.

These are measurements of the managed builds on one Windows machine. They do not establish a general speedup. The second protocol changes process order, warm-up and iteration count together. It tests whether a difference persists under those conditions. It cannot attribute a difference to an individual change. No runtime setting was relaxed for the refactor.

### Method and reproduction

Windows 10 build 19045, .NET 10.0.14, workstation GC, 32 logical processors visible to .NET and runtime-default tiering. Each size ran six alternating pairs in separate processes, with the original first on odd pairs. All 24 main runs passed. The focused checks added 24 processes. No suite or build jobs from this validation ran alongside the timed trials.

The [runner](../StorageBenchmarks.Transactions/ProductionGate/RepositorySqlComparison.cs) used synthetic data, a single caller, standard indexes, `MetadataOnly`, durable writes and `WriteThrough` for the log stores. Both builds used the same options. The timing runs disabled the runner's optional features. The separate encrypted notification check above exercised the relevant features. The comparison covers embedded .NET access. It excludes TCP, SQL timing, native interop, cold-media claims and mobile-device performance.

Each query checked its count and [six-field checksum](../StorageBenchmarks.Transactions/ProductionGate/ProductionGateModels.cs). The workload checked full contents on reopen. The CSVs give all six p50 values per build, the medians of process p50s and p95s, process-wide allocation per operation and the number of slower or faster pairs. Ties count toward neither. Each difference is the percentage change in the two medians. Timings at the clock's resolution, such as an in-memory existence test, are weak percentage comparisons.

Run the following from each Release output directory with a fresh output name per run. Use an isolated scratch directory for the process temp path and results. The comparison switch selects the existing harness and `--only-interfacedb` restricts it to local providers.

```powershell
$runner = './StorageBenchmarks.Transactions.dll'
$common = @('--sql-comparison', '--only-interfacedb', '--include-atlas',
    '--segment-durability=WriteThrough', '--cache=MetadataOnly', '--indexes=standard',
    '--seed-batch=200', '--compare-ordinal-strings')
$both = @('--compare-serializers', '--read-probes', '--features=none')
dotnet $runner @common @both --records=2000 --iterations=25 --mutation-limit=100 --warmup-ms=1000 --output=local-2k.json
dotnet $runner @common @both --skip-file --records=10000 --iterations=100 --mutation-limit=250 --warmup-ms=3000 --output=local-10k.json
$atlas = @('--skip-segment', '--skip-file', '--features=none', '--queries-only', '--iterations=500', '--mutation-limit=250')
dotnet $runner @common @atlas --records=10000 --query-kind=Prefix --warmup-ms=5000 --output=atlas-10k.json
dotnet $runner @common @atlas --records=2000 --query-kind=Contains --warmup-ms=3000 --output=atlas-2k.json
dotnet $runner @common --compare-serializers --read-probes --features=notifications,storage-events,encryption --records=2000 --iterations=10 --mutation-limit=100 --warmup-ms=250 --output=enabled.json
```

The focused runs include the runner's ordinal prefix and suffix controls. For the functional suite, build `InterfaceDB.sln` in Release and run [Test-AllSuites.ps1](../Scripts/Test-AllSuites.ps1). The [package manifest](../Scripts/PackageProjects.json) lists the local package inputs.

### Measured binary identities

SHA-256 prefixes distinguish the local builds, which shared the same version number. A dash marks a library introduced by this split.

| Assembly | Before | After |
| --- | --- | --- |
| `StorageBenchmarks.Transactions` | 82759AB99C077AD6 | CAF80DD57B53C85E |
| `InterfaceDB.Storage.AtlasCore` | B1B09E280EDE52B6 | 128DA76FA3F81F6B |
| `Idb.Libraries` | 64F47263360092AB | 145F188C232C455F |
| `InterfaceDB.Core.Abstractions` | - | CB4D6DE0A91B0AE9 |
| `InterfaceDB.Core` | - | DE76AD4392453D33 |
| `InterfaceDB.Storage.Abstractions` | - | A9515235E24F530D |
| `InterfaceDB.Storage.File` | - | 4BC5DFFD5F2FBA08 |
| `InterfaceDB.Storage.Memory` | - | 6D0204FC585CC611 |
| `InterfaceDB.Storage.SegmentCore` | B3D24FADF53680DB | 6BC5ACD7DF7EDA3D |
| `InterfaceDB.Serialization.Protobuf` | EF54889D4EB489CF | AF4600F1C5F7717F |
