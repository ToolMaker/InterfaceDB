# TCP record access performance

20 December 2026 · Windows x64 · Release · SegmentCore · Local TLS

**The biggest saving comes from fetching less data.** With 5,000 six-field test objects and record protection enabled, optimization reduced a typical MessagePack storage-key read from 70.45 to 2.77 ms and a repeated durable update from 73.55 to 5.48 ms. Use a physical record ID when you already have one. A business-ID expression still requires a complete authorized snapshot.

[Main measurements](measurements/tcp-record-performance-20261220.csv) · [Alternating calls](measurements/tcp-record-paired-20261220.csv) · [Longer runs](measurements/tcp-record-longer-20261220.csv) · [Choosing a read](tcp-repository.md#choosing-a-read)

## How much does the security change cost?

**Opaque** uses the original trusted-client path. The storage envelope crosses the TLS connection. **Protected** uses `WithRecordAccess` on both ends. The storage envelope stays on the host. The client receives a physical ID, revision and approved field values. The host enforces a write policy on the proposed update. Both paths use fresh TLS sessions, signed JWTs, subject isolation and durable writes. A negative result is possible because the protected path can carry fewer bytes. The comparison measures the net difference between protocols, including where the serialization, encryption and validation run and how much data crosses the wire.

For the 5,000-record MessagePack base case, the difference between protected and opaque medians in separate processes shrank substantially.

| Operation | Before optimization | After optimization |
| --- | ---: | ---: |
| Read by storage key | +6.567 ms (+10.3%) | +0.113 ms (+4.2%) |
| Update one existing record | +7.576 ms (+11.5%) | +0.330 ms (+6.4%) |

Separate processes also respond to JIT warm-up and machine load. I repeated the comparison with both modes active in one process, alternating order. This is the closer estimate of the **incremental cost on the optimized build**. Positive numbers are extra milliseconds for record protection. Negative values mean the protected path measured faster in that workload. Treat small differences near zero cautiously.

| Operation | MessagePack base | Protobuf base | MessagePack extra | Protobuf extra |
| --- | ---: | ---: | ---: | ---: |
| Read by storage key | -0.127 | -0.076 | -0.084 | -0.109 |
| Update one existing record | -0.006 | -0.019 | -0.019 | -0.007 |
| Catch up one changed key | -0.123 | -0.115 | -0.100 | -0.130 |
| Catch up with no changes | -0.172 | -0.152 | -0.185 | -0.146 |
| Search by business ID | +1.548 | +4.182 | -3.105 | +1.398 |
| Search by age, 474 matches | +0.970 | +4.141 | -2.141 | +2.183 |
| New client, logical-key API | +3.819 | +5.289 | +1.418 | +3.525 |
| New client, exact ID | -0.122 | -0.084 | -0.102 | -0.137 |

Repeated point operations cost about the same with either protocol here. Across the four profiles, the typical difference on an update was less than 0.02 ms in either direction. For MessagePack base saves, the middle half of group differences ran from −0.195 to +0.209 ms. This spread is larger than the median difference. A first logical-key lookup or an expression search can cost several milliseconds more with the protected view. No fixed percentage applies across record counts or storage formats. Keep host-side protection for clients that need restricted access.

**Base** keeps the mandatory transport and data-scope checks. **Extra** adds AES-GCM storage encryption, disposable change notifications, metrics and traces. Encryption runs on the trusted client in opaque mode and on the host in protected mode. In both profiles Protobuf and MessagePack refer to the storage envelope. The built-in protected field view uses MessagePack for either storage format. Optional watchers, physical storage events and background maintenance were excluded in both profiles.

## What improved with protection enabled?

The table shows the original protected implementation and the same features after optimization. Times are milliseconds. Allocations are mean managed KiB per operation across both client and server in the benchmark process. They measure allocation volume, which differs from live memory.

| Profile, 5,000 records | Operation | Median before | Median after | p95 before | p95 after | KiB before | KiB after |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| MessagePack Base | Read by storage key | 70.45 | 2.77 | 77.11 | 3.59 | 34,238.57 | 290.78 |
| MessagePack Base | Update one existing record | 73.55 | 5.48 | 78.34 | 6.60 | 35,615.82 | 1,033.57 |
| Protobuf Base | Read by storage key | 73.73 | 2.74 | 92.20 | 3.60 | 33,709.13 | 290.34 |
| Protobuf Base | Update one existing record | 76.11 | 5.50 | 92.65 | 6.55 | 35,086.25 | 1,034.07 |
| MessagePack Extra | Read by storage key | 96.22 | 2.90 | 105.60 | 4.66 | 44,520.64 | 313.18 |
| MessagePack Extra | Update one existing record | 98.97 | 5.37 | 115.92 | 6.74 | 45,921.44 | 1,079.79 |
| Protobuf Extra | Read by storage key | 100.83 | 2.79 | 121.41 | 4.10 | 43,441.40 | 312.81 |
| Protobuf Extra | Update one existing record | 101.72 | 5.88 | 136.15 | 7.42 | 44,836.39 | 1,077.01 |

| Profile, 1,000 records | Key read before | Key read after | Save before | Save after |
| --- | ---: | ---: | ---: | ---: |
| MessagePack Base | 27.94 | 2.88 | 30.64 | 5.34 |
| Protobuf Base | 29.28 | 3.17 | 30.45 | 5.48 |
| MessagePack Extra | 37.46 | 3.12 | 39.13 | 5.70 |
| Protobuf Extra | 39.56 | 3.11 | 40.20 | 5.74 |

A fresh repository knows no keys. When an application has the exact `EnvelopeCacheKey`, `ITcpRecordReader<T>.GetByRecordIdAsync` can read a single record without first building a collection directory. The ordinary storage-key API supports grouping and verifies collection limits. Both operations below create and dispose a new client on every call and use a warm server. These are different APIs on the optimized build.

| Protected, 5,000 records | Key API median | Exact ID median | Key API KiB | Exact ID KiB |
| --- | ---: | ---: | ---: | ---: |
| MessagePack Base | 35.62 | 4.02 | 12,200.50 | 93.21 |
| Protobuf Base | 39.61 | 4.55 | 11,672.33 | 93.01 |
| MessagePack Extra | 63.83 | 4.51 | 22,581.17 | 116.24 |
| Protobuf Extra | 65.32 | 4.18 | 21,508.35 | 116.26 |

## Where performance still varies

The following are the short runs with 5,000 records and base features. All figures are pooled medians in milliseconds. The final column measures the change from the original protected build to the optimized protected build. The release comparison includes other code changes since preview.20.

### MessagePack

| Operation | Preview.20 opaque | Initial opaque | Initial protected | Final opaque | Final protected | Protected change |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Read by storage key | 61.21 | 63.88 | 70.45 | 2.65 | 2.77 | -96.1% |
| Update one existing record | 63.94 | 65.97 | 73.55 | 5.15 | 5.48 | -92.5% |
| Catch up one changed key | 6.64 | 6.59 | 6.42 | 2.73 | 2.62 | -59.2% |
| Catch up with no changes | 4.27 | 4.24 | 4.21 | 2.53 | 2.53 | -39.7% |
| Search by business ID | 107.47 | 108.86 | 100.89 | 106.57 | 109.76 | +8.8% |
| Search by age, 474 matches | 68.37 | 71.69 | 76.34 | 78.19 | 80.31 | +5.2% |

### Protobuf

| Operation | Preview.20 opaque | Initial opaque | Initial protected | Final opaque | Final protected | Protected change |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Read by storage key | 60.20 | 62.60 | 73.73 | 2.89 | 2.74 | -96.3% |
| Update one existing record | 63.54 | 66.66 | 76.11 | 5.40 | 5.50 | -92.8% |
| Catch up one changed key | 6.78 | 6.89 | 6.59 | 2.75 | 2.97 | -54.9% |
| Catch up with no changes | 4.33 | 4.69 | 4.25 | 2.65 | 2.65 | -37.6% |
| Search by business ID | 97.13 | 103.64 | 106.45 | 106.98 | 123.00 | +15.5% |
| Search by age, 474 matches | 71.33 | 69.34 | 77.43 | 81.49 | 76.53 | -1.2% |

In the base profile the short-run business-ID searches regressed by 8.8% with MessagePack and 15.5% with Protobuf. MessagePack range latency rose 5.2%. The Protobuf range median improved 1.2%, while its p95 rose from 98.14 to 144.37 ms. The business-ID query runs first in a new process and can be particularly sensitive to warm-up. No outliers were removed.

### Longer protected runs

To check whether those regressions persisted, both protected builds ran again using 128 measurements per operation and two independent processes per build and serializer. The second pass reversed the build order. These results include all 256 measured calls in each cell, kept apart from the short runs.

| Storage | Search | Median before | Median after | Change | p95 before | p95 after |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| MessagePack | Search by business ID | 71.85 | 63.71 | -11.3% | 117.09 | 120.14 |
| MessagePack | Search by age, 474 matches | 69.99 | 58.56 | -16.3% | 78.51 | 67.19 |
| Protobuf | Search by business ID | 73.16 | 66.00 | -9.8% | 134.93 | 127.93 |
| Protobuf | Search by age, 474 matches | 69.99 | 62.36 | -10.9% | 78.92 | 70.75 |

The longer runs showed 9.8–16.3% lower search medians. MessagePack business-ID p95 still rose from 117.09 to 120.14 ms. These results describe sustained use. Applications that search only a few times per process may see the short-run costs. Neither search pushes predicates down to SegmentCore. A general expression still loads the authorized snapshot and builds temporary client indexes. When the physical record ID is known, use the direct read instead of constructing an expression.

## Why the difference is possible

- A typed repository can retain physical IDs, sizes and revisions in an account-bound directory. It opens a new authenticated lease on every call and checks server change history before using this metadata. The directory retains neither domain objects nor authorization decisions. It costs memory proportional to key count. A grouped lookup may also build an ordered key set.
- One exact ID can use the existing point-read protocol. Logical-key reads and updates still enforce aggregate limits. A large or expired change window falls back to a bounded snapshot. A custom provider that cannot guarantee complete change history must disable `UseChangeTrackingForKeyedOperations`.
- Keyed writes validate indexed values without constructing a full transient search index. Revisions, durable atomic batches, scope checks, conflict handling and host policy remain active. A just-modified record may be read during refresh and again by the host before its next update. A successful save never advances the client's change cursor speculatively.
- The stock field projection binds property accessors once and writes the allowed fields directly behind the revision header. The storage serializer remains independent. Custom projections keep their own byte arrays. The host keeps a separate editable copy so policy can compare it with the authoritative record.
- SegmentCore can reuse one decoded change journal per store when the physical partition and freshly read journal bytes match exactly. It caps this optimization at 8,192 entries and 1 MiB of serialized bytes. The decoded representation can use more memory. A commit failure invalidates this optimization.
- The general multi-operation write session still takes a full snapshot, including composed remote-first operations that need to check logical uniqueness. The direct typed TCP results measure neither offline synchronization nor all operations of a mobile application.

### Mapping alone

A separate in-memory probe used the same two-field MessagePack profile on each build. It took the final warmed pass of nine windows of 25,000 operations with 10,000 warm-up calls per path. It excludes TLS, policy callbacks and disk I/O. The probe checked the view bytes and stored revision. The storage envelope was 207 bytes and the field view plus revision was 23 bytes in both versions. Those sizes exclude the ID and network frame.

| Work per object | Before µs | After µs | Before bytes | After bytes |
| --- | ---: | ---: | ---: | ---: |
| Encode the editable fields | 0.167 | 0.157 | 224 | 72 |
| Apply the edit to a detached copy | 0.182 | 0.103 | 232 | 48 |
| Encode and frame the permitted view | 0.298 | 0.161 | 480 | 112 |
| Decode the view | 0.309 | 0.192 | 480 | 88 |
| Build, seal and serialize for storage | 0.383 | 0.376 | 424 | 424 |
| Read and unwrap the stored value | 0.337 | 0.338 | 296 | 296 |
| Read, unwrap, encode and frame the view | 0.632 | 0.475 | 776 | 408 |
| Read, copy, apply, store and build the reply | 1.329 | 1.070 | 1,472 | 920 |

Two experiments were discarded. A grouped physical log read made the protected range slower and allocated more in its trial. Advancing the change cursor with an extra post-save request had mixed latency and raised allocation volume by about 19–22%. Neither experiment is included in the optimized build.

## Test design and reproducibility

- Windows 10 Pro 10.0.19045 x64, AMD Ryzen 9 3950X, 16 cores, 32 logical processors, .NET SDK 10.0.403, .NET 10.0.14, workstation GC. A loopback TCP host used SegmentCore WriteThrough and a per-subject policy. Only synthetic data and disposable credentials were used.
- The main matrix contains 140 independent processes and 23,800 measured calls. Each operation had three warm-ups and 25 measured calls per process. Most configurations have four repeats, with 100 pooled samples. The 5,000-record extra profile has two repeats and 50 samples. Opaque and protected order reverses on alternate repeats. The last two repeats also interleave builds. The median averages the two middle values for even counts. The p95 uses nearest rank.
- The runner seeds in batches of 500. The initial and final snapshots check every application field. Queries check identity, count and complete values. Reads check the physical key and revision. Saves update the same record, change an indexed field and require an advancing revision. Delta checks cover no changes and repeated changes to one key. The extra profile also checks notification delivery separately from registration. Each run verifies an empty second-subject snapshot. The optimized runner checks the exact ID against that other subject too.
- The paired mode uses two separate hosts and stores in one process and times calls sequentially. There are two processes per storage format and feature profile, with 32 warm-up pairs and 128 measured pairs per operation per process. The second call often took longer regardless of protocol. Each comparison therefore averages the two protected calls and subtracts the average of the two opaque calls in the order opaque, protected, protected, opaque. The table shows the median across 128 such groups in each cell. This adds 16,384 measured calls. The separate longer runs add 7,168 calls.
- All 14 Release test projects passed with 2,328 tests passed, 15 skipped and zero failures. Skips were filesystem-specific cases covering Unix permissions, case sensitivity and link behavior. The transport suites passed 380 and 435 tests respectively. The benchmark self-test also passed.
- These measurements cover one active caller on Windows loopback. They do not establish mobile, WAN, multi-client, power-loss or SQL Server performance. In particular, a network round trip may cost more than all the measured local processing. No connection pooling, weaker durability or bypass of authorization was used.

### Build identities

| Variant | Transport assembly module ID |
| --- | --- |
| Preview.20 release | `d79a7d82-b7e1-4609-ac41-78cdff0750ac` |
| Working tree before the optimization | `23bc25f7-32b2-4c7e-b3fe-6fb8ad28cd36` |
| Optimized working tree | `ca9ba3e5-cde7-40bd-a5ee-af1e5dff3e2b` |

The initial snapshot included the uncommitted record-protection work on top of `1e147c8`. A saved copy of those assemblies supplied the initial comparison. The release control used the preview.20 NuGet binaries for the transport, core, authentication and SegmentCore, with its matching tagged Protobuf implementation. The release workload added the same storage-key measurement. Only the optimized build has the two new fresh-client measurements. The initial snapshot cannot be reconstructed from the base commit alone.

### Running it again

Use a dedicated temporary folder for the process, and a new output path for every run. Run the following from the repository root in PowerShell. The benchmark creates and disposes its own databases. The JSON comparison output is retained.

```powershell
$run = Join-Path 'C:\Temp' ("InterfaceDB-RecordTiming-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path $run | Out-Null
$oldTemp, $oldTmp = $env:TEMP, $env:TMP
try {
    $env:TEMP = $env:TMP = $run
    dotnet build StorageBenchmarks.Transactions -c Release
    $dll = 'StorageBenchmarks.Transactions/bin/Release/net10.0/StorageBenchmarks.Transactions.dll'
    $case = @('--typed-tcp-comparison', '--records=5000', '--features=none')
    dotnet $dll @case --iterations=25 "--output=$run/opaque.json"
    dotnet $dll @case --iterations=25 --record-access "--output=$run/protected.json"
    dotnet $dll @case --iterations=128 --paired-record-access "--output=$run/paired.json"
} finally {
    $env:TEMP, $env:TMP = $oldTemp, $oldTmp
}
```

Add `--protobuf` for Protobuf. Change `--features=none` to `--features=all` for extra features. The linked CSV files include the individual timings in measurement order separated by a vertical bar. See the [runner guide](../StorageBenchmarks.Transactions/ProductionGate/SQL_COMPARISON.md) and [typed workload](../StorageBenchmarks.Transactions/ProductionGate/TypedTcpComparison.cs).
