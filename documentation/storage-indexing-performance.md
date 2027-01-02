<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Storage, Indexing, And Performance

InterfaceDB supports File, SegmentCore, Atlas and [Memory](memory-repository.md). In preview.19, [linked reads](relationships.md)
can combine two registrations. A selective link can use both exact indexes before retrieving
objects. File takes fresh coordinated snapshots, so its read cost grows with the number of
stored files. See the guide for bounded reads, authorization and fallback behavior.

For the preview.13 remote policy features, see
[choosing an access policy for performance](data-access-policies.md#choosing-a-policy-for-performance).
It separates required user/group/tenant boundaries from index tuning, records ownership-check
costs, and explains why raw scoped-read timings do not predict complete application latency.

## Current File Storage

Current layout:

```text
Data/
  1.0.0/
    <key>.mpk
```

Each object envelope is one payload file. This keeps the model simple and makes local object writes independent across files.

Strengths:

- easy local storage;
- simple inspection and cleanup;
- independent per-object writes;
- good fit for desktop/mobile/Unity/local-first apps;
- natural file-system watcher integration;
- good isolation for cross-process writes to different objects.

Costs:

- broad predicate scans need many file reads unless objects are cached or indexed;
- OS file metadata operations matter;
- many small files behave differently from a single database file;
- SQL-style range and join behavior requires secondary indexes or a different provider.

## Envelope Catalog

The envelope cache is always maintained as the metadata catalog:

```text
logical key -> physical key -> envelope metadata
```

It is not optional. It prevents normal repository operations from needing to scan the data directory for known identities.

Object instances are separate. They are retained only when configured through `[StorageCached]`, `Envelope.CacheObjectInstance`, or policy.

## Equality Lookup

Storage-key equality is the envelope catalog's job.

For `StorageObjectCardinality.Single`, a logical key has one physical object.

For `Multiple`, a logical key can have more than one physical object:

```text
john-smith -> john-smith-0
john-smith -> john-smith-1
```

Equality lookup is effectively:

```text
O(1 + k)
```

where `k` is the number of physical objects in the logical group.

## Search Indexes

Use [Choosing and configuring indexes](indexes.md) for mode combinations, plan inspection and the two DI factories. Object caching, resident index rows and persisted [restart data](local-search-indexes.md) can be tuned independently. Compare initial build, repeated searches, time to the next search after edits, shutdown and restart. The [TCP results](tcp-comparison-20261224.md) show why a single warm lookup cannot predict startup.

Indexes are above the envelope catalog. They are used for property predicates:

- `Age >= 18`
- `Role == "Student"`
- `Phone.StartsWith("+27", StringComparison.Ordinal)`
- `Email.EndsWith("@example.com", StringComparison.Ordinal)`
- `Name.Contains("ann")`

The managed index provider supports these operations.

- exact equality;
- comparable range;
- string prefix;
- reversed string suffix;
- adaptive-gram literal substring containment;
- cost-aware `AND` candidate selection and conditional intersection;
- `OR` union.

Index results store physical envelope keys, not object copies. The repository then materializes exact envelopes.

The [planner](query-planning.md#planning-an-and) groups range limits by property and uses live cardinality estimates. It starts with the path expected to return the fewest candidates, breaking ties by cost. It adds an intersection only when the projected reduction pays for building and intersecting another key set. Object-load cost
is weighted more heavily in metadata-only mode than in strong-object mode.
Unsupported and negative terms can remain residual filters behind a positive
index anchor. An `OR` falls back to a scan if any branch cannot safely produce
candidates.

For current measurements, see [planner, journal and TCP search](performance-results.md#planner-journal-and-tcp-search). The [profiling guide](performance-profiling.md#time-and-space-complexity) separates the work performed from the memory held at once and the bytes allocated over an operation.

## Why File Storage Can Still Compete

SQL Server is a highly optimized single-engine relational system. InterfaceDB's current file provider is doing different work:

- creates storage envelopes;
- stores concrete implementation metadata;
- maintains an envelope catalog;
- may update search indexes;
- supports migrations;
- supports file watcher reconciliation;
- supports whole-envelope and field-level encryption;
- serializes object graphs;
- coordinates cross-process writes.

The current object-materialization gate shows competitive `StrongObject` hot-cache range, broad-prefix, and broad-conjunction behavior on its development workload. SQLite remains substantially faster for selective exact/suffix queries, provider startup, and independently durable writes. Every timed query returns complete objects, but InterfaceDB's startup index rebuild deserializes the records and populates its strong cache before query timing while SQLite maps new objects from rows. Use `MetadataOnly` for the canonical fresh managed object-materialization comparison. The useful conclusion is that the object repository can compete on matching query shapes—not that files beat SQL universally.

## Performance Direction

Compare the same work over the same path. [Network comparisons](../README.md#database-performance) include transport and materialization. [Cache comparisons](../README.md#cache-performance) separate in-process access from network requests. See the [archive](performance-archive.md) for earlier embedded runs.

| Provider | Where records live |
| --- | --- |
| [File](getting-started.md) | A separate file for each record |
| [SegmentCore](segment-core-storage-provider.md) | Append-only logs with checkpoints, recovery and compaction |
| [Atlas](guide/storage.md) | Storage groups selected by physical key prefix |
| [Memory](memory-repository.md) | Resident snapshots with optional backing repositories |

[Property indexes](indexes.md) run in memory. Choose the lookup algorithm and the repository holding index rows independently. Eligible stores can use [local index checkpoints](local-search-indexes.md) to reduce restart work. Always retain the authoritative records.

## Selective Object Caching

Object caching can improve read-heavy scenarios. InterfaceDB supports three repository object-cache modes:

- `MetadataOnly`: retain envelope metadata only; each query result is freshly read and deserialized, making this the canonical storage-to-object benchmark mode.
- `WeakObject`: retain a private committed object and encoded snapshot weakly; live caller copies keep the cache entry usable, and releasing them permits collection.
- `StrongObject`: retain a private committed object and encoded snapshot strongly until cache update/removal. Each read materializes a separate caller copy; reference identity is not shared.

Example:

```csharp
[StorageCached]
public sealed class Employee : IPerson
{
}
```

If employees are marked as cached, the repository skips file reads and materializes independent copies from committed cached bytes through the configured serializer. No extra serialization is needed on a cache hit. Unsaved changes stay private, including nested lists and arrays. Weak caching remains usable while callers hold their copies; otherwise the GC may collect the private object and the next read falls back to storage.

The [December comparison](indexed-reads-20261212.md#retained-objects-and-concurrent-readers)
measures both cache modes with isolated reads. It also covers misses during
collection and the [weak-reference fix](indexed-reads-20261212.md#checks-after-the-weak-cache-fix).
When concurrent readers see an expired weak entry, the built-in storage
envelopes clear only the reference they observed. A newly installed reference
survives. A provider implementing its own `IObjectEnvelope<TContract>` is
responsible for safely retiring expired references. The shared lookup helper
reports a miss without clearing the custom envelope's slot.

The 21 October committed-cache isolation change adds materialization/allocation costs. Earlier strong/weak cache timings in this document measured shared objects and are not measurements of the new implementation. The [three-build Windows/SQL comparison](performance-proposal-review-20261020.md#windows-three-build-comparison--21-october-2026) records faster selective cached searches alongside slower direct reads, large cached results and scans. A1 improves uncached SegmentCore paths by skipping unused context work; its effect on warm cached copies is small.

Future storage engines can use object pointers and page/catalog metadata to move the read head past cached objects and avoid unnecessary object payload reads.

This is one reason the current file provider should not be treated as the final performance ceiling.

## Benchmark Commands

Run the canonical fresh managed object-materialization quick gate first:

```powershell
.\Scripts\Test-ProductionGate.ps1 -Quick -Cache metadata
```

See [Current Performance Results](performance-results.md) before interpreting isolated benchmark output.

The older 50k BenchmarkDotNet suite remains useful for targeted microanalysis:

```powershell
$env:INTERFACEDB_BENCH_PERSON_COUNT="50000"
$env:INTERFACEDB_BENCH_MAX_CONCURRENCY="16"
$env:INTERFACEDB_BENCH_BULK_BATCH_SIZE="16384"
$env:INTERFACEDB_BENCH_SINGLE_WRITE_BUFFER="true"

dotnet run -c Release --project .\StorageBenchmarks.Transactions -- --run-all
```

The full suite includes metadata-only, weak object-cache, and strong object-cache InterfaceDB query benchmarks. The metadata-only tests repeatedly materialize objects from file storage and are canonical when comparing fresh managed objects. Strong-object results are separately useful for the normal hot indexed-query profile. Neither mode is automatically a physical cold-media test because the operating-system page cache may remain warm.

InterfaceDB-only file tests:

```powershell
dotnet run -c Release --project .\StorageBenchmarks.Transactions -- --filter *FileSystem*
```

Validate and benchmark the isolated query planner and substring index:

```powershell
dotnet run -c Release --project .\StorageBenchmarks.Transactions -- --planner-validate
dotnet run -c Release --project .\StorageBenchmarks.Transactions -- --planner-quick
dotnet run -c Release --project .\StorageBenchmarks.Transactions -- --planner-benchmark --filter "*" --job short
```

On the recorded 100,000-item .NET 10 ShortRun, adaptive-gram `Contains` took
44.36 microseconds versus 3,173.83 microseconds for a full ordinal scan. For a
broad in-memory conjunction, always intersecting took 5,480.59 microseconds
versus 2,426.34 microseconds for the best single index plus residual filtering;
the cost-aware strong-cache plan correctly retained the single path at
2,503.28 microseconds. These isolated numbers measure index/set work, not file
materialization, which is why the planner applies a higher avoided-load value
to metadata-only repositories.

## Profiling

Use the direct profile targets when investigating hot paths:

```powershell
dotnet run -c Release --project .\StorageBenchmarks.Transactions -- --profile filesystem-store
dotnet run -c Release --project .\StorageBenchmarks.Transactions -- --profile filesystem-indexed-store
dotnet run -c Release --project .\StorageBenchmarks.Transactions -- --profile filesystem-selective-indexed-query
```

See [Performance Profiling](performance-profiling.md).

## Production Gate

Index microbenchmarks intentionally exclude persistence and object materialization.
Before drawing product conclusions, run the production gate against embedded SQLite
and, when configured, SQL Server. Timed queries return and validate complete objects;
`MetadataOnly` is the canonical fresh-object profile and `StrongObject` is an explicitly
hot InterfaceDB cache profile. The separate startup timing includes InterfaceDB object
deserialization and index rebuilding but stops before a separately issued query; the
relational counterpart only opens a connection. The gate also measures durability profiles, mixed
concurrent mutations, final data integrity, and terminated-writer recovery.

```powershell
.\Scripts\Test-ProductionGate.ps1 -Quick -Cache metadata
```

See [Production Benchmark And Stress Gate](production-benchmark-gate.md) for the
full soak matrix and interpretation constraints.
