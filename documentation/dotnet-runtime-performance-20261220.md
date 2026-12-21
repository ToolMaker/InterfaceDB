# InterfaceDB on .NET 10 and .NET 11

20 December 2026 · Windows x64 · Release · synthetic data · one caller

**Ship the protected TCP changes in the next preview with the existing `net10.0` library target.** Test .NET 11 as a consuming application in CI. Keep a separate .NET 11 library target under consideration if a measured workload benefits from specific .NET 11 APIs.

For an app with many broad SegmentCore reads and metadata caching, .NET 11 is worth a trial. Across eight rounds, moving the app to 11 with the existing libraries reduced the median time to return 3,251 MessagePack objects from 3.05 to 2.87 ms. Recompiling the libraries moved it to 2.86 ms. The longer protected TCP test had nearly identical median update times on both runtimes and worse early delays on .NET 11. Durable single inserts lost throughput. The results do not justify requiring consumers to upgrade.

[Comparison data](measurements/dotnet-runtime-performance-20261220.csv) · [Every run](measurements/dotnet-runtime-runs-20261220.csv) · [Earlier comparison of the TCP protocols](tcp-record-performance-20261220.md)

## What an upgrade changes

| Variant | App target | InterfaceDB libraries | Runtime | Question |
| --- | --- | --- | --- | --- |
| A | .NET 10 | .NET 10 | 10.0.16 | What does the current build do? |
| B | .NET 10 | .NET 10 | 11.0.1 | What if only the runtime changes? |
| C | .NET 11 | .NET 10 | 11.0.1 | What can an app gain while keeping the same library files? |
| D | .NET 11 | .NET 11 | 11.0.1 | What does rebuilding the six libraries used by the benchmark add? |

**A → C** is the consumer decision. **C → D** is the NuGet targeting decision. B uses an explicit runtime override as a diagnostic. All four variants explicitly selected the intended runtime. A and B share their entire build output. C and D share their application binaries. In C, the six original library DLLs were substituted into a private copy of D's output. A separate package test checks NuGet asset selection.

The benchmark uses the optimized working tree based on `1e147c88ef`. It includes unreleased changes. The previous security comparison used a different runtime patch and different process conditions. This comparison reran both sides on the same day with the new protected code.

## Reading the results

Times are in milliseconds unless stated. Lower times mean faster calls. For throughput, higher is better. A percentage compares the median of the per-process results using the earlier variant as the denominator. The count beside each change reports how often the new variant was faster in the same round. A median can favor a different variant from the majority of rounds when the size of the differences varies. The comparison CSV includes the paired differences and sensitivity to leaving out one round.

MP means MessagePack and PB means Protobuf. Each refers to the storage serializer. A protected TCP response carries an approved field view encoded with MessagePack in both cases.

## Local repositories

### Searches on 10,000 objects

The age query returns 948 objects. The combined filter selects 3,251 students aged 40 or older. Each timed query materializes every matching object. The first table uses the metadata cache, so reads still materialize stored records.

Median milliseconds per call with MetadataOnly.

| Operation | A | B | C | D | A → B | A → C | C wins | C → D | D wins |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| SegmentCore MP · Age range | 0.982 | 0.945 | 0.937 | 0.938 | -3.8% | -4.6% | 7/8 | +0.2% | 5/8 |
| SegmentCore MP · Role and age | 3.05 | 2.87 | 2.87 | 2.86 | -5.7% | -5.7% | 7/8 | -0.3% | 3/8 |
| SegmentCore PB · Age range | 1.01 | 0.966 | 0.923 | 0.914 | -4.8% | -9.0% | 8/8 | -1.0% | 4/8 |
| SegmentCore PB · Role and age | 2.96 | 2.84 | 2.77 | 2.75 | -4.1% | -6.4% | 8/8 | -0.7% | 5/8 |
| Atlas MP · Age range | 1.58 | 1.53 | 1.56 | 1.57 | -2.8% | -1.4% | 6/8 | +1.3% | 3/8 |
| Atlas MP · Role and age | 3.87 | 3.86 | 3.87 | 3.85 | -0.2% | 0.0% | 6/8 | -0.5% | 3/8 |
| Atlas PB · Age range | 1.37 | 1.35 | 1.35 | 1.38 | -1.4% | -1.3% | 5/8 | +2.5% | 3/8 |
| Atlas PB · Role and age | 3.64 | 3.57 | 3.58 | 3.59 | -1.9% | -1.8% | 6/8 | +0.5% | 4/8 |

The strongest repeatable gains were in SegmentCore. A .NET 11 application using the original libraries cut these four query times by 4.6–9.0% and reduced p95 by 7.1–15.3%. It won seven or eight rounds in every case. Rebuilding the libraries on .NET 11 changed the same medians by at most 1.0% in either direction. For Atlas, A → C changed the four medians by 0.0–1.8% after rounding. The first four SegmentCore MessagePack combined-filter rounds had suggested a 14.4% reduction. The next four showed 5.2%, and the result across all eight was 5.7%.

Comparing the two blocks helps separate repeatable differences from changes in background load. These are changes in elapsed time between the app upgrade and the baseline.

| Operation | A → C rounds 1–4 | A → C rounds 5–8 | All rounds | Median paired change | C wins |
| --- | ---: | ---: | ---: | ---: | ---: |
| SegmentCore MP · Role and age | -14.4% | -5.2% | -5.7% | -7.6% | 7/8 |
| SegmentCore MP · Age range | -4.4% | -3.2% | -4.6% | -4.3% | 7/8 |
| SegmentCore PB · Role and age | -9.5% | -6.4% | -6.4% | -7.6% | 8/8 |
| SegmentCore PB · Age range | -5.8% | -6.9% | -9.0% | -7.9% | 8/8 |
| Atlas MP · Role and age | -5.2% | +0.2% | 0.0% | -1.4% | 6/8 |
| Atlas MP · Age range | +0.1% | -1.1% | -1.4% | -2.5% | 6/8 |
| Atlas PB · Role and age | -6.1% | +0.8% | -1.8% | -4.5% | 6/8 |
| Atlas PB · Age range | -5.3% | 0.0% | -1.3% | -1.4% | 5/8 |

### Object caching

The StrongObject mode uses the same data, indexes and queries. Repeat reads can use cached objects. This is a queries-only profile. It leaves the original 10,000 records in place.

| Operation | A | C | A → C | C wins | D | C → D | D wins |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| SegmentCore MP · Age range | 0.559 | 0.552 | -1.2% | 3/8 | 0.560 | +1.4% | 4/8 |
| SegmentCore MP · Role and age | 2.01 | 2.13 | +5.9% | 1/8 | 2.07 | -2.7% | 5/8 |
| SegmentCore PB · Age range | 0.560 | 0.574 | +2.5% | 2/8 | 0.572 | -0.3% | 3/8 |
| SegmentCore PB · Role and age | 1.99 | 1.98 | -0.7% | 5/8 | 2.09 | +5.5% | 2/8 |
| Atlas MP · Age range | 0.549 | 0.557 | +1.4% | 2/8 | 0.550 | -1.3% | 5/8 |
| Atlas MP · Role and age | 2.06 | 2.07 | +0.4% | 4/8 | 2.03 | -1.7% | 4/8 |
| Atlas PB · Age range | 0.560 | 0.579 | +3.5% | 2/8 | 0.565 | -2.5% | 5/8 |
| Atlas PB · Role and age | 1.94 | 1.98 | +1.9% | 3/8 | 2.01 | +1.9% | 3/8 |

With StrongObject, the same SegmentCore MessagePack combined query took 2.01 ms in A and 2.13 ms in C. The .NET 10 app won seven of eight rounds. Total times in this cache mode were still lower than with metadata alone. The two cache settings show why a single percentage would misrepresent the impact on an application.

### Known keys, indexed updates and deletes

Median milliseconds with MetadataOnly. The point read uses a key resolved before timing. Its timing is close enough to clock resolution that a fraction of a microsecond can look large as a percentage.

| Operation | A | C | A → C | C wins | D | C → D | D wins |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| SegmentCore MP · Read by physical key | 0.0035 | 0.0035 | 0.0% | 2/8 | 0.0035 | 0.0% | 1/8 |
| SegmentCore MP · Business ID | 0.0080 | 0.0084 | +5.6% | 4/8 | 0.0083 | -1.2% | 2/8 |
| SegmentCore MP · Indexed update | 0.194 | 0.202 | +4.3% | 3/8 | 0.212 | +5.0% | 5/8 |
| SegmentCore MP · Delete | 0.184 | 0.189 | +3.2% | 5/8 | 0.199 | +4.9% | 3/8 |
| SegmentCore PB · Read by physical key | 0.0037 | 0.0037 | 0.0% | 3/8 | 0.0037 | +1.4% | 2/8 |
| SegmentCore PB · Business ID | 0.0083 | 0.0079 | -3.6% | 7/8 | 0.0079 | 0.0% | 3/8 |
| SegmentCore PB · Indexed update | 0.207 | 0.202 | -2.7% | 5/8 | 0.216 | +7.0% | 3/8 |
| SegmentCore PB · Delete | 0.183 | 0.186 | +1.7% | 4/8 | 0.200 | +7.4% | 3/8 |
| Atlas MP · Read by physical key | 0.0035 | 0.0034 | -4.3% | 4/8 | 0.0033 | 0.0% | 1/8 |
| Atlas MP · Business ID | 0.0079 | 0.0074 | -6.3% | 7/8 | 0.0075 | +2.0% | 3/8 |
| Atlas MP · Indexed update | 0.202 | 0.201 | -0.2% | 5/8 | 0.211 | +4.8% | 4/8 |
| Atlas MP · Delete | 0.198 | 0.191 | -3.2% | 4/8 | 0.193 | +1.1% | 2/8 |
| Atlas PB · Read by physical key | 0.0037 | 0.0037 | 0.0% | 4/8 | 0.0037 | 0.0% | 3/8 |
| Atlas PB · Business ID | 0.0083 | 0.0084 | +1.2% | 4/8 | 0.0082 | -3.0% | 3/8 |
| Atlas PB · Indexed update | 0.218 | 0.209 | -4.1% | 5/8 | 0.219 | +4.9% | 3/8 |
| Atlas PB · Delete | 0.206 | 0.204 | -0.9% | 4/8 | 0.200 | -2.1% | 4/8 |

### File and the explicit flush setting

This independent test used 2,000 records per provider. The combined filter returns 648 objects. File used the durable File provider. SegmentCore and Atlas both used ExplicitFlush. That matches [SegmentCore's portable flush setting](../InterfaceDB.Storage.SegmentCore/InterfaceDbProvider/SegmentCoreRepositoryOptions.cs). [Atlas defaults to WriteThrough](../src/InterfaceDB.Storage.Atlas/AtlasCoreContracts.cs) in its [portable options](../src/InterfaceDB.Storage.Atlas/InterfaceDbProvider/AtlasCoreRepositoryOptions.cs). The benchmark specifies other settings explicitly, so the results describe each test configuration. Since dataset size and flush setting both changed, compare runtimes within each row only.

| Operation | A | C | A → C | C wins | D | C → D | D wins |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| File MP · Role and age | 12.11 | 12.08 | -0.2% | 2/4 | 12.17 | +0.7% | 1/4 |
| File MP · Indexed update | 5.19 | 5.21 | +0.4% | 1/4 | 5.19 | -0.4% | 2/4 |
| File PB · Role and age | 12.03 | 11.95 | -0.7% | 4/4 | 12.40 | +3.8% | 0/4 |
| File PB · Indexed update | 5.18 | 5.28 | +1.9% | 1/4 | 5.28 | +0.1% | 2/4 |
| SegmentCore MP · Role and age | 0.588 | 0.546 | -7.0% | 4/4 | 0.547 | +0.1% | 2/4 |
| SegmentCore MP · Indexed update | 3.11 | 3.11 | -0.2% | 2/4 | 3.07 | -1.0% | 3/4 |
| SegmentCore PB · Role and age | 0.603 | 0.577 | -4.2% | 4/4 | 0.559 | -3.1% | 3/4 |
| SegmentCore PB · Indexed update | 3.13 | 3.10 | -1.1% | 3/4 | 3.07 | -0.8% | 3/4 |
| Atlas MP · Role and age | 0.695 | 0.682 | -1.8% | 4/4 | 0.657 | -3.7% | 3/4 |
| Atlas MP · Indexed update | 3.17 | 3.12 | -1.6% | 3/4 | 3.12 | +0.2% | 2/4 |
| Atlas PB · Role and age | 0.680 | 0.674 | -0.9% | 2/4 | 0.690 | +2.3% | 1/4 |
| Atlas PB · Indexed update | 3.15 | 3.12 | -1.0% | 3/4 | 3.10 | -0.6% | 4/4 |

For MessagePack, the change in File time was under 1% for both operations. Typical SegmentCore updates took about 3.11 ms on both runtimes with ExplicitFlush. File I/O and durable flushes did not show a large benefit from retargeting.

### Allocation check

Mean managed bytes per call, summarized by the median across eight processes for each build. The range and the combined filter have different access patterns.

| Query | A | B | C | D | A → C |
| --- | ---: | ---: | ---: | ---: | ---: |
| Metadata · MP · Age range | 842,439 | 912,130 | 912,122 | 912,122 | +8.3% |
| Metadata · MP · Role and age | 2,967,843 | 2,967,717 | 2,967,859 | 2,967,783 | 0.0% |
| Metadata · PB · Age range | 740,040 | 809,731 | 809,724 | 809,712 | +9.4% |
| Metadata · PB · Role and age | 2,616,888 | 2,616,498 | 2,616,512 | 2,616,490 | 0.0% |
| Strong · MP · Age range | 802,932 | 872,621 | 872,663 | 872,635 | +8.7% |
| Strong · MP · Role and age | 2,834,400 | 2,834,468 | 2,834,713 | 2,834,412 | 0.0% |
| Strong · PB · Age range | 700,556 | 770,244 | 770,253 | 770,244 | +9.9% |
| Strong · PB · Role and age | 2,483,296 | 2,483,204 | 2,483,194 | 2,483,194 | 0.0% |

The age filter over 948 objects allocated about 68 KiB more on runtime 11 in both engines, with either serializer and either cache setting. That increase also appeared in B, where the application binaries stayed fixed. The 3,251-object filter did not show the same increase.

**Cause confirmed in an isolated run.** EventPipe allocation samples for the original DLLs pointed to [SortedBucketRangeIndexStrategy.Search](https://github.com/ToolMaker/InterfaceDB/blob/1e147c88efee43b7d205affc1c237dd15a3eb99e/Idb.Libraries/Implementation/Indexes/SearchIndexStructures.cs#L722). The index reserves a set for the full result, then calls `UnionWith` for each age bucket. In a small reproduction with the same six groups of 158 distinct storage keys each, the starting capacity was 1,103. On 10.0.16 it stayed there. On 11.0.1 the first union reduced capacity to 197 and later unions grew it to 431, 919 and 1,931. This operation allocated 22,416 bytes on 10 and 92,144 bytes on 11, a difference of 69,728 bytes. These numbers describe the tested runtimes and key distribution.

**Separate experiment.** A temporary core library compiled for .NET 10 added the keys individually to the pre-sized set. No production code was modified. Each of four order-balanced rounds measured 1,500 range queries on 10,000 SegmentCore objects per variant after 3.5 seconds of warmup. Benchmarking used MessagePack, MetadataOnly, WriteThrough, standard indexes, and no profiling. All 16 processes passed, with 948 results per query. See the [experiment data](measurements/dotnet-range-allocations-20261220.csv).

| Runtime and method | Median (ms) | p95 (ms) | Managed bytes per query |
| --- | ---: | ---: | ---: |
| 10, current union | 0.9564 | 1.7120 | 842,374 |
| 10, per-key add | 0.9550 | 1.7047 | 842,149 |
| 11, current union | 0.9181 | 1.5973 | 912,055 |
| 11, per-key add | 0.9075 | 1.5236 | 842,072 |

On 11 the experiment cut allocations by 7.7%, median time by 1.2% and p95 by 4.6%. All four rounds favored the change on each measure. On 10 the median changed by less than 0.2% and the rounds split evenly. The original and experimental libraries passed the same 89 focused search, indexing, range and numeric cases on each runtime. That is 356 passing executions.

This is a candidate for a separate optimization. Before adopting it, compare small ranges, single buckets, skewed buckets, many distinct values and stores with heavy deletions. Keep the existing comparer, result semantics and capacity estimate. The experiment requires no .NET 11-only API.

## Protected TCP

Every timed TCP operation used the [opt-in record access path](tcp-record-access.md), loopback TLS, signed JWTs, subject partitioning, a bounded partition key index, a host write policy and durable SegmentCore storage. The same process ran both endpoints. Each run checked the initial and final snapshots, expected view contents, identifiers, revisions, change deltas and that the other subject received zero records. The extra profiles also verified the subscription stayed open, received an initial hint and a later change, and recorded telemetry without drops or export failures. A notification may combine several changes.

### Longer run, 192 calls per operation

| Measure | Observation |
| --- | --- |
| Read by known storage key | The median moved from 2.05 to 2.08 ms. Three of four rounds favored .NET 10. |
| Update | Medians were 3.80 and 3.78 ms. Each runtime won twice. The 95th percentile grew from 4.40 to 5.02 ms in the .NET 11 app, with a slower result in every round. |
| Search by age | Returning 474 objects took 4.0% less time at the median and 3.1% less time at p95. All four rounds favored the .NET 11 app for both statistics. |
| Expression by business ID | The median improved 3.2%, but p95 rose 20.7%. Expression evaluation still requires an authorized snapshot. A known storage key avoids that work. |

Median milliseconds per call, MessagePack storage, base features.

| Operation | A | B | C | D | A → B | A → C | C wins | C → D | D wins |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Read by key | 2.05 | 2.12 | 2.08 | 2.08 | +3.6% | +1.7% | 1/4 | 0.0% | 2/4 |
| Update | 3.80 | 3.80 | 3.78 | 3.83 | +0.2% | -0.5% | 2/4 | +1.3% | 2/4 |
| Business ID | 58.51 | 56.77 | 56.64 | 57.65 | -3.0% | -3.2% | 4/4 | +1.8% | 0/4 |
| Age range | 56.88 | 54.44 | 54.58 | 54.73 | -4.3% | -4.0% | 4/4 | +0.3% | 2/4 |
| No changes | 1.91 | 1.92 | 1.93 | 1.91 | +1.0% | +1.1% | 2/4 | -0.8% | 2/4 |
| One changed key | 2.35 | 2.44 | 2.42 | 2.44 | +3.7% | +2.8% | 2/4 | +1.1% | 1/4 |
| New client, storage key | 32.28 | 32.24 | 31.98 | 31.77 | -0.1% | -0.9% | 4/4 | -0.7% | 3/4 |
| New client, exact ID | 3.41 | 3.43 | 3.36 | 3.42 | +0.4% | -1.5% | 3/4 | +1.6% | 1/4 |

### Why the short and long update results differed

The first MessagePack base test measured 96 calls per operation and found a 9.9% median increase on updates in A → C. The independent longer block gave essentially the same median in A and C. Splitting each long run into halves shows that slower calls were concentrated earlier, particularly for updates and business-ID searches. This is an exploratory breakdown. It leaves all observations in the full comparison. It does not identify the cause, and a half of a longer run does not reproduce an independently started shorter process.

| TCP operation and calls | A median | C median | Change | A p95 | C p95 | Change |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Update · 1–192 | 3.80 | 3.78 | -0.5% | 4.40 | 5.02 | +14.0% |
| Update · 1–96 | 4.00 | 4.16 | +4.1% | 4.49 | 5.37 | +19.5% |
| Update · 97–192 | 3.64 | 3.64 | -0.1% | 4.12 | 4.14 | +0.6% |
| Business ID · 1–192 | 58.51 | 56.64 | -3.2% | 105.75 | 127.64 | +20.7% |
| Business ID · 1–96 | 65.56 | 66.12 | +0.9% | 120.03 | 135.03 | +12.5% |
| Business ID · 97–192 | 56.55 | 54.04 | -4.4% | 65.10 | 62.88 | -3.4% |
| Age range · 1–192 | 56.88 | 54.58 | -4.0% | 65.07 | 63.03 | -3.1% |
| Age range · 1–96 | 56.74 | 54.38 | -4.2% | 64.36 | 62.80 | -2.4% |
| Age range · 97–192 | 56.88 | 54.64 | -3.9% | 65.40 | 63.73 | -2.6% |

### Shorter runs and optional work

Median milliseconds per call, 96 calls per operation. Base keeps the transport and scope protections above. Extra adds storage encryption with AES-GCM, a disposable subscription, metrics and traces. Physical storage events, directory watchers and background maintenance were off. These are benchmark switches. The test changed no product defaults.

| Operation | A | C | A → C | C wins | D | C → D | D wins |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Base MP · Read by key | 2.30 | 2.23 | -3.1% | 3/4 | 2.41 | +8.3% | 3/4 |
| Base MP · Update | 4.37 | 4.81 | +9.9% | 0/4 | 4.96 | +3.2% | 2/4 |
| Base MP · Age range | 59.55 | 57.54 | -3.4% | 3/4 | 57.01 | -0.9% | 3/4 |
| Extra MP · Read by key | 2.31 | 2.57 | +11.3% | 2/4 | 2.50 | -2.8% | 2/4 |
| Extra MP · Update | 4.36 | 4.57 | +4.8% | 2/4 | 4.67 | +2.2% | 1/4 |
| Extra MP · Age range | 82.64 | 82.98 | +0.4% | 2/4 | 83.34 | +0.4% | 1/4 |
| Extra PB · Read by key | 2.33 | 2.44 | +4.8% | 1/4 | 2.18 | -10.5% | 3/4 |
| Extra PB · Update | 4.40 | 4.77 | +8.5% | 1/4 | 4.65 | -2.5% | 2/4 |
| Extra PB · Age range | 84.51 | 82.69 | -2.2% | 4/4 | 82.45 | -0.3% | 1/4 |

The extra profiles had no consistent improvement on single-record reads or updates. The next step for an application sensitive to startup delays is to measure its first requests and its long-lived steady state separately.

## Inserts

Durable objects per second with WriteThrough and standard indexes. Each row covers eight rounds per variant. The four variants wrote the same logical data. All opened the store again and verified the contents, including the three warmup groups.

| Engine and batch size | A | B | C | D | A → C | C wins | C → D | A → D |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| SegmentCore MP · One per call | 5,181 | 4,943 | 4,848 | 5,012 | -6.4% | 2/8 | +3.4% | -3.3% |
| SegmentCore PB · One per call | 4,853 | 4,575 | 4,496 | 4,606 | -7.4% | 2/8 | +2.4% | -5.1% |
| Atlas MP · One per call | 4,665 | 4,452 | 4,335 | 4,498 | -7.1% | 2/8 | +3.8% | -3.6% |
| Atlas PB · One per call | 4,661 | 4,417 | 4,297 | 4,401 | -7.8% | 1/8 | +2.4% | -5.6% |
| SegmentCore MP · 200 per call | 33,641 | 34,074 | 31,844 | 33,584 | -5.3% | 3/8 | +5.5% | -0.2% |
| SegmentCore PB · 200 per call | 29,718 | 29,796 | 28,148 | 29,562 | -5.3% | 2/8 | +5.0% | -0.5% |
| Atlas MP · 200 per call | 26,979 | 25,944 | 26,473 | 26,487 | -1.9% | 4/8 | +0.1% | -1.8% |
| Atlas PB · 200 per call | 30,512 | 30,787 | 31,939 | 28,442 | +4.7% | 7/8 | -10.9% | -6.8% |

Keeping the original libraries in a .NET 11 app reduced individual insert throughput by 6.4–7.8% on this machine. Rebuilding the libraries recovered some of that difference. The fully rebuilt stack still trailed A by 3.3–5.6%. Bulk throughput varied across engines and formats. For example, the .NET 11 application with the original libraries improved Atlas Protobuf batch throughput by 4.7% and won seven of eight rounds. Compiling the libraries for 11 gave up that gain. The two SegmentCore batch results with the full rebuild were within 0.5% of A.

## Serialization without storage or transport

Median microseconds per object. Each value divides a measured 128-record batch by 128. Timings include the benchmark loop. They do not measure network or storage work.

| Operation | A | B | C | D | A → B | A → C | C wins | C → D | D wins |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| MP · Encode | 0.3676 | 0.3637 | 0.3613 | 0.3598 | -1.1% | -1.7% | 3/4 | -0.4% | 1/4 |
| MP · Decode | 0.5062 | 0.4930 | 0.4934 | 0.4977 | -2.6% | -2.5% | 4/4 | +0.9% | 2/4 |
| MP · Read revision | 0.0211 | 0.0207 | 0.0203 | 0.0207 | -1.9% | -3.7% | 2/4 | +1.9% | 0/4 |
| PB · Encode | 0.6508 | 0.6535 | 0.6523 | 0.6465 | +0.4% | +0.2% | 2/4 | -0.9% | 3/4 |
| PB · Decode | 0.7004 | 0.6980 | 0.6957 | 0.6973 | -0.3% | -0.7% | 2/4 | +0.2% | 2/4 |
| PB · Read revision | 0.2906 | 0.2988 | 0.3020 | 0.3000 | +2.8% | +3.9% | 0/4 | -0.6% | 3/4 |

Decoding took 2.5% less time for MessagePack in C and 0.7% less time for Protobuf. Both formats round-tripped the fixture, and each produced identical serialized bytes across all four variants and all rounds, as checked by the digest of 8,192 length-prefixed payloads. The test data averaged 270.5 bytes per object for MessagePack and 153.5 for Protobuf. These checks cover this fixture only.

## Package and behavior checks

1. All 13 [listed packages](../Scripts/PackageProjects.json) were packed on a private, offline test feed from the original Release DLLs with a temporary package version. All passed the [package content check](../Scripts/Test-PublicPackageBoundary.ps1), which currently requires one allowed assembly under `lib/net10.0`. The [relationships sample](../samples/InterfaceDB.Relationships/Program.cs) restored into separate empty caches for .NET 10 and 11 and ran successfully in each. Both selected the same `net10.0` compile and runtime assets. File hashes matched the original DLLs. This verifies resolution for all packages and execution of the exercised code paths.
2. Four [protected host integration](../InterfaceDB.Transport.Tests/HostProcessTests.cs) combinations passed with client and host as separate processes. The client/host pairs were 10/10, 10/11, 11/10 and 11/11. Both processes loaded the original `net10.0` transport build through the local packages. The sample used TLS, the username/password provider and a subject policy. It checked create, a server-controlled counter, normalized data, update, restart, read and delete. The isolated launcher selected each host explicitly and recorded runtime versions and transport module IDs on both starts.
3. The same 38 direct transport checks and 14 synchronized repository checks passed on three configurations. They covered the original libraries on runtime 10, the original libraries on runtime 11 and the experimental libraries on runtime 11. These were the same compiled test assemblies with pinned runtime settings. Host traces verified the actual runtime, and the test names matched in all three sets. The total was 156 passing executions of the same 52 cases, with no skips. The full solution was outside this test.
4. All 224 performance processes passed their correctness checks. The per-run CSV covers 1,639,040 time samples, including setup, lookups and codec batches. The samples measure different units of work. The raw samples were checked against every row's median, mean and p95. The summary comparisons were recomputed from the per-run data with values rounded to nine decimal places before counting wins to avoid floating-point differences in ties.

The app and host can move to different runtimes in either order in this tested setup. Both used the same updated InterfaceDB code. This does not validate an older transport package talking to a new protected endpoint. [Record access](tcp-record-access.md) still requires matching configuration on both ends. The exercise used no public feed for output and changed no project targets.

## Method and reproduction

- **Machine** — Ryzen 9 3950X, 16 cores, 32 logical processors, 32 GiB RAM, Windows 10 build 19045, x64, Samsung SSD 980 PRO 1 TB NVMe. The test drive was low on free space, about 3 GiB during much of the run. This was a shared workstation. Ambient CPU and disk contention varied. Treat small differences as directional, especially for disk writes and sub-microsecond operations.
- **Versions** — Release builds from .NET SDK 10.0.403 and 11.0.101. The isolated processes used [runtime 10.0.16](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) and [runtime 11.0.1](https://dotnet.microsoft.com/en-us/download/dotnet/11.0) with workstation GC. Each recorded its actual framework, GC mode and processor count. All tests used locally generated data. There was no SQL server, cloud backend or production account.
- **Build control** — The test preserved the declared package versions. The .NET 11 application resolved seven Microsoft.Extensions dependencies from the shared framework instead of app-local DLLs. That difference is part of A → C. The application and framework are identical in C and D. The six measured libraries are the core, authentication, SegmentCore, AtlasCore, transport and Protobuf. MessagePack and protobuf-net binary hashes matched in every variant. The portable debug metadata matched 483 source documents across the ten projects checked, excluding generated build output. The scratch build completed with eight NU1510 warnings for existing package references and two IDB002 warnings for demo contracts whose baseline files were absent from the temporary copy. Neither demo contract is used by the benchmark.
- **Scheduling** — Fresh processes ran sequentially. Each block of four rounds used ABDC, BCAD, CDBA and DACB, rotating the first sequence across workloads. Each variant occupied each position once in a block. The order of local providers and the serializer-only order reversed on even rounds. Every round was retained. A second block tested inserts and local searches again after the machine's performance changed. The first and second TCP lengths remain independent.
- **Statistics** — Within each process the median averages the middle pair for an even sample count. The built-in runner reports the lower middle value in that case, so the CSV recomputes the median from individual calls. The 95th percentile uses nearest rank. The report takes the median across processes for each statistic, including p95. For writes, throughput equals all timed objects divided by the elapsed writer window. It cannot be reconstructed from median latency. Bytes are average managed allocations across the whole process during measurement. They include validation and other active work. They differ from peak process memory. Each comparison uses separate processes for the paired rounds. Repeated calls within each process help characterize its distribution.
- **Data and checks** — Fixtures have ID, name, age, role, content and revision. Local queries materialize the complete results and check counts and field checksums. Snapshot comparisons check all objects and fields before and after reopening. Each 10,000-record mutation run updates 500 distinct indexed objects, verifies a reopen, deletes those objects and verifies 9,500 remain. Each 2,000-record run does the same for 100 objects and verifies 1,900 remain. Queries with StrongObject finish with all 10,000 records. Local runs check that secondary indexes remain enabled.
- **Timing** — Each local query profile preheats all shapes for 3.5 seconds per engine and format, then warms each shape five times and measures it 55 times. Key reads have 16 warmups and 1,000 measurements. Inserts warm three groups before measuring 2,000 individual calls or 100 batches of 200. TCP seeds 5,000 objects in batches of 500, then uses three warmups and 96 or 192 measurements per operation. Codec runs warm each format for two seconds and each operation for 32 batches, then measure 2,000 batches of 128 records.
- **Scope** — The client and server share a process in each timed TCP run. A separate compatibility test runs the host and client in different processes. The timing results do not establish performance for mixed deployment, a WAN, server GC, Linux, mobile AOT, Blazor WebAssembly, concurrent users or a power cut.

### Runner options

Use the Release [benchmark project](../StorageBenchmarks.Transactions/StorageBenchmarks.Transactions.csproj) in isolated output directories. Use separate runtime roots and `dotnet exec --fx-version <runtime> <runner.dll> <options> --output=<unique.json>`. Use a task-specific scratch directory for each process. Append `--reverse` on even rounds to the local and codec profiles.

| CSV workload | Options |
| --- | --- |
| tcp | `--typed-tcp-comparison --record-access --records=5000 --iterations=96 --features=none` |
| longtcp | As tcp with `--iterations=192` |
| secure | As tcp with `--features=all` |
| pb | As secure with `--protobuf` |
| codec | `--serializer-comparison --codec-only --codec-warmup-ms=2000 --iterations=2000 --records=8192` |
| local | Local options below plus `--records=10000 --iterations=55 --mutation-limit=500 --seed-batch=200 --read-probes --warmup-ms=3500 --compare-ordinal-strings` |
| cache | As local with `--cache=StrongObject --queries-only` and no mutation limit |
| single | Local options plus `--records=2000 --insert-only` |
| bulk | Local options plus `--records=20000 --insert-batch=200` |
| portable | As local with File included, `--segment-durability=ExplicitFlush --records=2000 --mutation-limit=100` |

The common local options are `--sql-comparison --only-interfacedb --include-atlas --skip-file --segment-durability=WriteThrough --compare-serializers --cache=MetadataOnly --indexes=standard --features=none`. Replace options as indicated in each row. For portable, remove `--skip-file`. The runner uses custom configurations, including four stripes in SegmentCore. The test harness selects optional work independently of production defaults.

The per-run CSV repeats process-level counters such as collection counts and peak working set on each operation row. Group by workload, round and variant before aggregating those counters. The comparison CSV keeps auxiliary setup, seed, existence and reopen measurements for inspection. A single startup observation within a process is insufficient to characterize startup tail latency. All codec time and allocation columns in the CSV refer to a 128-record batch.

### Build identity

The following SHA-256 values identify the two sets of binaries. Variant C uses the runner from D and the six InterfaceDB libraries from A. The separate range experiment records its core DLL hashes in its own CSV.

<details>
<summary>Binary hashes and fixture digests</summary>

| Assembly | 10 build | 11 build |
| --- | ---: | ---: |
| Idb.Libraries | `64F47263360092AB6D075D01549730ACB9413CF186708CEA3A5BA9457A2D142A` | `384273851E5EB6E47447A0FD5EB038AF8F3E8575DBFA72B1B35CD788D3B40B5C` |
| InterfaceDB.Transport | `D2B69BE22BE690D80B5EDDC064B66E4DDAE95A06F884BE80AFB427CFB6BB399D` | `8F0A5F9F9F8A954C606EE3E2D348DD80F4E79A37EC992CA75D7C300C595399E3` |
| InterfaceDB.Authentication | `D0E091A4EC8146FBF03A3E84776B28C8164B065ACD049F92629D000800CE8E07` | `8ACBDCB155EBAF0DE7D80088BBD654DC98F791CA4AF6080C908DB4CE7BD4F097` |
| InterfaceDB.Storage.SegmentCore | `B3D24FADF53680DB782DFDB2FA8F02AB828609A3004CE6254E3433B7617D156F` | `FDD0C0CC0878410B6D7068CA63A96857DCD453D01E3A2FF85B6FA2D365730E62` |
| InterfaceDB.Storage.AtlasCore | `B1B09E280EDE52B667F03100E1B6A0EF89517B4212ED33487FBED3C5753C7969` | `0618433034BF071DE51B8AE0DCA4A6E4D976820FBC127D0B43EBBAAC43FC317B` |
| InterfaceDB.Serialization.Protobuf | `EF54889D4EB489CFD2EBB1A43A6365B25362900223FF81E89F932B06E1BB0114` | `DD3E0BCF57FEA2DA6AB1D7FF9DD13D740175095D2FB7C0303F834805571C652B` |
| StorageBenchmarks.Transactions | `82759AB99C077AD6BA70FE1525FCDD693D1478465A34086C83D66526594C95AE` | `CA9AEEFB436630C98780E5316B12E058918D31112FE4D4F302AEE43E20EF463B` |
| MessagePack | `68E41E8747B1C7E10779DE260CB0F4736A4F632C2A2E1923B75BFE94EB817F93` | `68E41E8747B1C7E10779DE260CB0F4736A4F632C2A2E1923B75BFE94EB817F93` |
| protobuf-net | `0D3A337DD921652389F68CAE13A373A8956838F50D96580A258CDD8FF068CA23` | `0D3A337DD921652389F68CAE13A373A8956838F50D96580A258CDD8FF068CA23` |

- MessagePack fixture digest `706B0855A828AF494C683BEC50DFF51F5839510F22D6402884113835F7E82A7F`
- Protobuf fixture digest `8D50585A7BC36ED973BA16FBEC3CE385F5BCB45B15ED5FEA920595B47BD2238B`

</details>
