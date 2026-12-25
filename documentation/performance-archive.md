# InterfaceDB performance archive

[Back to the comparison](../README.md#database-performance) · [Cache results](../README.md#cache-performance) · [Getting started](guide/getting-started.md)

Public reports and measurement files through preview.23 · Checked 25 December 2026

Choose a workload first. To compare databases across the network, use the TCP report. To measure how much a subscriber costs, use the embedded notification test with its own control. The different machines, versions, feature settings and data sizes make a single ranking misleading.

[Current results](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/performance-results.md) · [Official reading list](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/README.md#testing-and-performance) · [Network results](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/tcp-comparison-20261224.md) · [Caching](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/memory-cache-comparison-20261223.md) · [Cost of features](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/benchmark-profiles-20261213.md) · [All preview checks](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/README.md#earlier-releases)

## One network comparison in context

[24 December 2026 · preview.23 development build](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/tcp-comparison-20261224.md) · One 10,000-record pass per profile, one caller, separate client and server processes. Times are median milliseconds per operation, including the network and reconstruction of complete results. Lower is faster. Writes started with records already constructed in the application.

| Operation | InterfaceDB SegmentCore | SQL Server | MongoDB |
| --- | ---: | ---: | ---: |
| Exact search | 0.834 | **0.451** | 0.462 |
| Range returning 948 records | 7.691 | **3.480** | 7.483 |
| Ordinal suffix returning 20 records | **1.109** | 2.778 | 5.308 |
| Insert 200 records | 14.151 | 20.685 | **11.079** |
| Update 200 records | **12.535** | 15.247 | 26.351 |
| Update 200, then run two searches | 21.389 | **19.151** | 31.790 |

InterfaceDB used native SegmentCore with MessagePack, a saved index checkpoint and password login per TLS connection. SQL Server used Dapper for reads and updates, and bulk copy for inserts. MongoDB used journal acknowledgement. Batch atomicity and durability differ. This shared dataset had no JWT validation or encryption at rest on the InterfaceDB path.

Among these three profiles, SegmentCore led the suffix search and the update batch. MongoDB led the insert batch. SQL Server with Dapper led exact reads, range reads and the combined update and search. The final row uses the median of eight measured sequences. Adding separate medians would give a different number.

The original report also covers PostgreSQL, MySQL, RavenDB, CouchDB, Couchbase Server, SQLite, LiteDB and Couchbase Lite. The File and Atlas profiles use an HTTPS gateway. Use the gateway SegmentCore results when comparing those providers.

## What a subscriber costs

The [13 December embedded test](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/benchmark-profiles-20261213.md#cost-of-optional-work) timed 10,000 inserts in batches of 200. With local subscribers, timing ran through the last callback, which read all fields. Without subscribers, it stopped at the last acknowledgement. This measures completed work. A normal save can return while a subscriber is still running.

| Embedded path | Control, records/s | With notifications, records/s | Throughput change |
| --- | --- | --- | --- |
| SegmentCore · MessagePack | 29,753 | 22,722 | −23.6% |
| SegmentCore · Protobuf | 29,766 | 25,443 | −14.5% |
| Atlas · MessagePack | 20,240 | 17,239 | −14.8% |
| Atlas · Protobuf | 20,602 | 18,493 | −10.2% |

The feature gives writers and subscribers separate responsibilities. Delivery and filtering still use time and memory. The figures describe this subscriber, batch and run.

## Network calls and TCP searches

| Report or guide | What it covers |
| --- | --- |
| [Network comparison across 20 profiles](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/tcp-comparison-20261224.md) | Full reads, writes and end-to-end edits. Native TCP and the HTTPS gateway are labeled separately. |
| [First search and restart](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/tcp-comparison-20261224.md#index-costs-at-first-use-and-after-restart) | How the cost moves between startup and the first query. |
| [Protected records](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/tcp-record-performance-20261220.md) | Original paired and longer samples for the protected transport. |
| [Identity and revision checks](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/tcp-record-identity-20261223.md) | The cost of binding a write to the record and authenticated caller. |
| [Service lifetimes](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/dependency-injection-lifetimes.md) | Which services are shared and which stay with a call or connection. |
| [Server-side projection](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/tcp-projected-search-measurements.md) | Small-scale diagnostic of materialization and search work. |
| [Reusing a projected index](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/tcp-projected-index-reuse.md) | Cold and repeated requests. Read the eligibility conditions and scope of this earlier test. |
| [Transport conditions](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/tcp-transport.md) | Limits, framing and the context for transport timings. |
| [Routing and handover](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/network-managers.md) | Network management and failover scenarios, separate from storage throughput. |

## Events, caching and reporting

| Report or guide | What it covers |
| --- | --- |
| [Optional feature costs](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/benchmark-profiles-20261213.md#cost-of-optional-work) | Notifications, metrics, tracing, encryption and maintenance against a control. |
| [Embedded notification delivery](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/repository-notifications-performance-20260905.md) | Earlier measurements of subscribers and delivery work. |
| [Concurrent notification delivery](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/repository-notifications-parallel-performance-20260905.md) | Parallel writers, empty subscriptions and batching. |
| [Telemetry overhead](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/telemetry-performance-20261019.md) | Listener and export overhead. |
| [Memory and network cache comparisons](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/memory-cache-comparison-20261223.md) | Local, distributed and TCP cases with their own controls. |
| [Cache tuning](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/memory-cache-tuning-20261223.md) | Specific changes before the comparison. |
| [Committed cache reads](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/cache-read-profile-20261021.md) | The cost of preserving read isolation. |
| [Memory write modes](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/memory-repository.md) | How acknowledgement and persistence differ. |
| [Groups and cached pages](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/cache-and-groups.md) | Report results and page caches have separate workloads. |

## Embedded SQL comparisons, serializers and indexing

| Report or guide | What it covers |
| --- | --- |
| [RadixForge and SQL](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/radixforge-sql-20261221.md) | Text indexing and SQL comparisons, including update costs. |
| [Runtime comparison](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/dotnet-runtime-performance-20261220.md) | Matched application work on different .NET runtimes. |
| [Repository and SQL profiles](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/benchmark-profiles-20261213.md) | Bulk inserts with different batch sizes, full reads and feature costs. |
| [December SQL comparison](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/performance-sql-20261212.md) | File, SegmentCore, Atlas and SQL paths for the workloads in the report. |
| [Indexed reads](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/indexed-reads-20261212.md) | Search changes and result sizes. |
| [Serializer comparison](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/serializer-performance-20261212.md) | MessagePack and Protobuf costs. |
| [Protobuf and SQL](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/performance-protobuf-sql-20261104.md) | An earlier comparison with a different build. |
| [Protobuf validation](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/protobuf-validation-20261104.md) | Compatibility checks and the tested workload. |
| [Baseline](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/performance-baseline-20261020.md) | Starting point for the October changes. |
| [October SQL comparison](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/performance-sql-20261020.md) | Earlier before-and-after runs. |
| [SQLite diagnosis](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/interfacedb-sqlite-performance-diagnosis.md) | A closer look at where the time went. |
| [Proposal and three builds](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/performance-proposal-review-20261020.md) | Prototypes and correctness checks. Some changes were rejected. |
| [Preview.6 measurements](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/performance-preview6-20260905.md) | Early File and SegmentCore benchmarks. |
| [Choosing an index](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/indexes.md) | Trade-offs for exact, range and text searches. |
| [Restart catalogs](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/local-search-indexes.md) | Checkpoint and rebuild policies, including the TCP host. |
| [Query plans](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/query-planning.md#benchmarking) | How to measure candidate selection and filtering. |
| [Text search results](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/ContainsIndexBenchmarks/results/RESULTS.md) | Contains and multi-pattern experiments. |
| [Text index analysis](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/ContainsIndexBenchmarks/results/ANALYSIS.md) | Read, update and memory trade-offs. |
| [BenchmarkDotNet](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/ContainsIndexBenchmarks/results/BENCHMARKDOTNET.md) | Microbenchmarks for text indexing. |

## Access control, revisions and recovery

| Report or guide | What it covers |
| --- | --- |
| [Early isolation experiment](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/experiments/AccessPolicySelection/results-summary.md) | Design candidates tested in isolation. |
| [Access policy implementation](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/access-policy-production-20261028.md) | The TCP and JWT path, distinct from the password benchmark. |
| [Mixed data paging](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/policy-paging-review-20261028.md) | Shared and partitioned reads. |
| [Data access options](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/data-access-policies.md) | Choice of access boundary and performance implications. |
| [Preview.13 policy changes](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview13-release-notes.md) | Release behavior and scope of the earlier figures. |
| [Preview.13 checks](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/preview13-validation.md) | Validation for the policy release. |
| [Database account validation](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/native-account-validation-20261029.md) | Native account tests and limitations. |
| [File witness cost](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/security-validation-20261214.md#file-witness-cost-on-windows) | Security checks and overhead on Windows. |
| [Envelope revisions](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/envelope-revisions-qualification.md) | Revision correctness, verification and test conditions. |
| [Storage corrections](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/storage-correctness-upgrade.md) | Behavior to retain when interpreting speed changes. |
| [October follow-up](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/review-followup-20261020.md) | Compatibility, recovery and performance checks. |
| [December follow-up](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/review-followup-20261212.md) | Later review and validation. |
| [Managed engine split](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/engine-modules-validation.md) | Module boundaries and regression evidence. |

## Storage engine studies and measurement guides

| Report or guide | What it covers |
| --- | --- |
| [Engine design experiments](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/object-native-storage-engine-plan.md) | Early goals and baselines. |
| [First object log](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/object-log-phase-zero-results.md) | Prototype evidence. |
| [NVMe prototype](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/object-log-nvme-prototype-results.md) | Hardware conditions matter. |
| [SegmentCore prototype](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/segment-core-prototype-results.md) | Pre-release engine experiments. |
| [Stress and adversarial workloads](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/segment-core-adversarial-results.md) | Historical limits and failure cases. |
| [SegmentCore storage](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/segment-core-storage-provider.md) | Engine settings and storage measurements. |
| [SegmentCore transactions](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/segment-core-transactions.md) | Transactions, flushes and concurrency. |
| [Atlas storage](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/atlas-storage-provider.md) | Current grouping model. See the SQL and gateway comparisons above for timings. |
| [Embedded save paths](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/storage-fast-paths.md) | Which operations qualify. |
| [Engine dependencies](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/engine-modules.md) | Current module responsibilities. |
| [Architecture](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/architecture.md#benchmarks) | Benchmarks in the architecture guide. |
| [Storage and indexing](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/storage-indexing-performance.md) | Design and implementation choices. |
| [Performance profiling](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/performance-profiling.md) | Reproduce and interpret local diagnostics. |
| [Stress and benchmark checks](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/production-benchmark-gate.md) | Acceptance criteria for a new run. |
| [Historical targets and open work](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/roadmaps.md) | Read proposals and targets separately from completed measurements. |

## Repeat the tests

| Report or guide | What it covers |
| --- | --- |
| [Full SQL comparison](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/StorageBenchmarks.Transactions/ProductionGate/SQL_COMPARISON.md) | Test harness and measurement boundaries. |
| [Repository benchmarks](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/StorageBenchmarks.Repository/README.md) | Embedded repository scenarios. |
| [Notification benchmarks](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/StorageBenchmarks.Notifications/README.md) | Publisher and subscriber workload. |
| [Memory benchmarks](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/StorageBenchmarks.Memory/README.md) | Memory and cache profiles. |
| [Policy benchmark](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/StorageBenchmarks.AccessPolicy/README.md) | Policy checks and mixed paging. |
| [Text index benchmarks](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/ContainsIndexBenchmarks/README.md) | Text index harness. |
| [Policy experiment](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/experiments/AccessPolicySelection/README.md) | Isolated design comparison. |
| [Integration tests](https://github.com/ToolMaker/InterfaceDB/tree/c51ccffa33e2bdd397442af901a1fc776685a8d2/InterfaceDb.IntegrationTests) | Correctness checks for the application path. |

## Published measurement files

These 26 CSV and JSON files include the inputs published alongside the results. Some reports publish tables only. All repository links below point to the reviewed snapshot.

### Substring and suffix indexes

- [contains-concurrency-results.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/ContainsIndexBenchmarks/results/contains-concurrency-results.csv)
- [contains-mutation-results.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/ContainsIndexBenchmarks/results/contains-mutation-results.csv)
- [contains-query-results.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/ContainsIndexBenchmarks/results/contains-query-results.csv)
- [multi-pattern-results.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/ContainsIndexBenchmarks/results/multi-pattern-results.csv)
- [suffix-construction-results.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/ContainsIndexBenchmarks/results/suffix-construction-results.csv)

### Access policy, inputs and mixed paging

- [inputs-20261028.json](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/StorageBenchmarks.AccessPolicy/inputs-20261028.json)
- [mixed-paging-baseline-20261028.json](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/StorageBenchmarks.AccessPolicy/mixed-paging-baseline-20261028.json)
- [mixed-paging-patched-20261028.json](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/StorageBenchmarks.AccessPolicy/mixed-paging-patched-20261028.json)
- [results-20261028.json](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/StorageBenchmarks.AccessPolicy/results-20261028.json)

### .NET runtimes

- [dotnet-range-allocations-20261220.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/dotnet-range-allocations-20261220.csv)
- [dotnet-runtime-performance-20261220.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/dotnet-runtime-performance-20261220.csv)
- [dotnet-runtime-runs-20261220.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/dotnet-runtime-runs-20261220.csv)

### Envelope revisions

- [strong-after.json](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/envelope-revisions/strong-after.json)
- [strong-before.json](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/envelope-revisions/strong-before.json)

### Memory and cache delivery

- [memory-cache-20261223.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/memory-cache-20261223.csv)
- [memory-cache-tuning-20261223.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/memory-cache-tuning-20261223.csv)

### RadixForge and SQL

- [radixforge-insert-controls-20261221.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/radixforge-insert-controls-20261221.csv)
- [radixforge-runs-20261221.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/radixforge-runs-20261221.csv)
- [radixforge-sql-20261221.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/radixforge-sql-20261221.csv)
- [radixforge-update-periods-20261221.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/radixforge-update-periods-20261221.csv)

### TCP records, lifetimes and projection

- [tcp-lifetimes-20261223.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/tcp-lifetimes-20261223.csv)
- [tcp-projected-reuse-20261223.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/tcp-projected-reuse-20261223.csv)
- [tcp-record-identity-20261223.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/tcp-record-identity-20261223.csv)
- [tcp-record-longer-20261220.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/tcp-record-longer-20261220.csv)
- [tcp-record-paired-20261220.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/tcp-record-paired-20261220.csv)
- [tcp-record-performance-20261220.csv](https://github.com/ToolMaker/InterfaceDB/blob/c51ccffa33e2bdd397442af901a1fc776685a8d2/documentation/measurements/tcp-record-performance-20261220.csv)

## Coverage

The index includes the performance sections of the public README and documentation, the benchmark reports, available measurement files, relevant implementation guides, review notes and early engine studies. A guide can describe how to run a test without including a new measurement. Only work checked into the [public source snapshot](https://github.com/ToolMaker/InterfaceDB/tree/c51ccffa33e2bdd397442af901a1fc776685a8d2) is linked here. This review reused the recorded results. It did not repeat the benchmarks.
