# MessagePack and Protobuf in InterfaceDB

12 December 2026 · .NET 10 Release · Windows · baseline `216641e7` · development build after preview.18

## Choice of serializer

**Keep MessagePack as the default.** It encoded and decoded short records faster in isolation. Protobuf was much closer after the changes and was competitive on broad indexed reads. The smaller Protobuf envelope is worth testing for large populations of short records, particularly if storage or transfer size is the constraint. The File and typed TCP results give little reason to convert an existing store for latency alone.

The two serializers persist different formats. Keep the existing registration for a populated store. Switching the registration cannot convert the data. The built-in contract upgrade engines currently parse MessagePack. For Protobuf, plan an explicit, verified conversion and a separate contract upgrade strategy. A provider migration also needs a suitable logical fingerprint. All communicating endpoints must agree on the envelope format and schema. TCP still uses its existing command framing.

**How the results compare with SQL.** At 50,000 and 100,000 records both engines with either format led SQL Server with Dapper in four of the six searches and direct SQLite in five using metadata-only caching. Two of those wins depend on text index coverage. If broad reads dominate and memory is available, measure a retained object cache with server GC on the target host. The final section shows the memory and tail-latency trade-offs.

### Indexed age range with complete objects

All repository times are milliseconds per completed operation unless otherwise marked. MP means MessagePack and PB means Protobuf. Lower is better.

| Store | Returned | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server Dapper | SQLite |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10k | 948 | 1.06 | 1.05 | 1.06 | 1.10 | 1.34 | 1.12 |
| 50k | 4,758 | 9.33 | 8.33 | 8.47 | 8.10 | 6.06 | 18.13 |
| 100k | 9,522 | 38.21 | 34.84 | 25.17 | 25.15 | 13.20 | 39.29 |

All four InterfaceDB medians for the 948-row range beat SQL Server with Dapper on this machine. Dapper had a lower p95 at 1.54 ms versus 1.75–1.85 ms. SQL Server with Dapper led on both broad queries at 50,000 and 100,000 records. At 100,000 the two Atlas range medians were effectively tied. On SegmentCore, Protobuf took 34.84 ms against 38.21 ms for MessagePack. A codec-only ranking cannot predict those results.

## Serializer cost and envelope size

Times below are **microseconds per group of 128** in memory. Managed allocations in the last two columns are per record. A revision check reads the revision without constructing the entity. Four processes per build and case tested both formats in alternating order.

| Content | Format | Operation | Before µs | After µs | Time change | After p95 µs | Before B/row | After B/row |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Short | MessagePack | Encode 128 records | 60.10 | 47.95 | -20.2% | 51.15 | 328 | 328 |
| Short | MessagePack | Decode 128 records | 73.35 | 65.15 | -11.2% | 71.30 | 512 | 512 |
| Short | MessagePack | Check 128 revisions | 2.80 | 2.80 | +0.0% | 3.70 | 0 | 0 |
| Short | Protobuf | Encode 128 records | 629.95 | 84.40 | -86.6% | 89.15 | 1726 | 262 |
| Short | Protobuf | Decode 128 records | 107.05 | 90.55 | -15.4% | 96.45 | 896 | 512 |
| Short | Protobuf | Check 128 revisions | 48.95 | 38.60 | -21.1% | 41.00 | 280 | 0 |
| 4 KiB | MessagePack | Encode 128 records | 148.35 | 132.15 | -10.9% | 196.40 | 4392 | 4392 |
| 4 KiB | MessagePack | Decode 128 records | 145.10 | 136.95 | -5.6% | 180.80 | 8632 | 8632 |
| 4 KiB | MessagePack | Check 128 revisions | 3.10 | 3.10 | +0.0% | 3.35 | 0 | 0 |
| 4 KiB | Protobuf | Encode 128 records | 771.90 | 199.60 | -74.1% | 264.55 | 5786 | 4322 |
| 4 KiB | Protobuf | Decode 128 records | 183.25 | 175.30 | -4.3% | 214.55 | 9016 | 8632 |
| 4 KiB | Protobuf | Check 128 revisions | 50.55 | 40.40 | -20.1% | 42.85 | 280 | 0 |

The short-record envelope averaged 270.51 bytes with MessagePack and 153.52 with Protobuf, a 43.2% reduction. With 4,096 ASCII characters in the content field, the means were 4,331.64 and 4,215.77 bytes. The saving fell to 2.7%. The fixture uses MessagePack property names and a CLR type name, while Protobuf uses numbered fields and a registered type ID. Size depends on both the envelope and the record schema.

Each build produced the same SHA-256 digest within a given format and dataset, computed over every envelope with a little-endian length prefix. The encoded bytes are different between formats. Tests additionally check an independently constructed Protobuf fixture, mapped interface subtypes, encrypted fields, metadata, invalid input, Unicode, ordering and repeated reads.

### Existing stores and timestamps

The compatibility check used File, SegmentCore and Atlas with each serializer, first in plain mode and then with whole-record and field encryption. All 12 combinations passed four phases. The committed build wrote 256 records with two concrete types. The candidate reopened them, checked keys, revisions, Unicode, nulls, decimal values and UTC dates, updated one, removed one and added one. The committed build read the updated store and the candidate then reread it. These checks cover the two development snapshots with the same schema, format and keys.

**Date semantics differ between formats.** In a separate timestamp probe both builds produced identical bytes within each format. With this mapping MessagePack returned UTC for all three `DateTime.Kind` values. It retained the ticks for an unspecified date, and converted a local timestamp to UTC. Protobuf preserved both the ticks and the original kind. The timed workload has six fields and no dates. Keep the existing application time convention in mind before converting data.

## Where the time went

These exploratory comparisons test individual steps against the preceding code. Each cell is the median of two process medians. The changes overlap, so adding the percentages would overstate the gain.

| Isolated trial | Workload | Task | Dataset | Unit | Before | After | Time change |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Concrete schema lookup | Protobuf | Encode 128 records | 9,984 | µs | 637.25 | 96.35 | -84.9% |
| Read repeated headers | MessagePack | Decode 128 records | 9,984 | µs | 72.85 | 66.50 | -8.7% |
| Empty map and nil metadata | MessagePack | Encode 128 records | 9,984 | µs | 56.95 | 48.20 | -15.4% |
| Allow bounded decoding | SegmentCore Protobuf | Age ≥ 75 | 10,000 | ms | 3.78 | 1.38 | -63.5% |
| Allow bounded decoding | Atlas Protobuf | Age ≥ 75 | 10,000 | ms | 4.20 | 1.55 | -63.0% |
| Read nearby index entries together | SegmentCore MessagePack | Age ≥ 75 | 100,000 | ms | 65.74 | 45.84 | -30.3% |
| Read nearby index entries together | SegmentCore Protobuf | Age ≥ 75 | 100,000 | ms | 56.49 | 37.95 | -32.8% |
| Skip long gaps in sparse reads | Atlas MessagePack | Age ≥ 75 | 100,000 | ms | 36.43 | 25.58 | -29.8% |
| Skip long gaps in sparse reads | Atlas Protobuf | Age ≥ 75 | 100,000 | ms | 31.89 | 23.81 | -25.3% |

- **Protobuf writes.** CPU samples pointed to repeated serializer lookup for an interface without its own schema. The writer now uses the enrolled concrete schema in that case. An explicitly mapped interface still uses its declared type to preserve inheritance tags. The model is compiled and frozen before use.
- **Decoding.** Both readers reduce repeated header work. An optional key hint saves a string allocation only when the stored key matches. Mismatches still go through normal identity validation. Empty encrypted-field maps are allocated on demand, remain independently writable and retain the distinction between nil and empty where applicable.
- **Bounded parallelism.** SegmentCore and Atlas can decode independent Protobuf records on the existing bounded workers. The serializer and lifecycle must both support this. Key rotation and contextual encryption retain their existing read path. Custom callbacks and constructors must support concurrent use. Set `StoragePolicy.MaxReadConcurrency = 1` for serial decoding inside a batch. Separate callers can still run concurrently.
- **Physical reads.** SegmentCore resolves nearby paged checkpoint entries together under the same visibility lock, applying overlays before older entries and checking each key and checksum. Both engines split long spans between bounded workers. For sufficiently sparse groups of small frames they cap the permitted gap at 8 KiB or the smaller configured limit. Oversized frames retain the asynchronous path.

### Diagnostic read counters

| Provider | Selected MB | Earlier MB | Final MB | Earlier windows | Final windows |
| --- | ---: | ---: | ---: | ---: | ---: |
| Atlas MessagePack | 3.60 | 181.15 | 22.29 | 77 | 7091 |
| Atlas Protobuf | 2.57 | 129.95 | 6.06 | 39 | 7678 |
| SegmentCore MessagePack | 3.45 | 167.70 | 11.50 | 183 | 6771 |
| SegmentCore Protobuf | 2.42 | 125.70 | 12.82 | 44 | 5753 |

These counters cover the 100,000-record range and measure bytes requested by batched log reads. They exclude the initial scalar read, index I/O and the effects of the OS file cache. The first counter run used an intermediate build before the sparse-window and checkpoint changes. Selected frame counts and byte totals matched in both runs. More small reads can be expensive on cold or high-latency media. These builds keep the original coalescing limit on dense and asynchronous groups. The trade-off needs a separate cold-storage test before extrapolating to slower devices.

## How much each repository changed

Before uses the committed libraries from `216641e725477f290624258a1a57360286ac49bc`. After uses the optimized libraries. The two broad predicates are age ≥ 75 and student with age ≥ 40, in that order at each size. An improved pair has a lower p50 in the candidate process with the same workload and engine order. The SQL column uses SQL Server with Dapper from the candidate runs.

| Size | Rows | Provider | Format | Before | After | Time change | After p95 | Dapper p50 | Improved pairs |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10k | 948 | SegmentCore | MP | 1.34 | 1.06 | -20.5% | 1.75 | 1.34 | 3/3 |
| 10k | 948 | SegmentCore | PB | 3.71 | 1.05 | -71.7% | 1.75 | 1.34 | 3/3 |
| 10k | 948 | Atlas | MP | 1.27 | 1.06 | -16.7% | 1.84 | 1.34 | 3/3 |
| 10k | 948 | Atlas | PB | 3.43 | 1.10 | -67.9% | 1.85 | 1.34 | 3/3 |
| 10k | 3,251 | SegmentCore | MP | 5.44 | 4.68 | -13.9% | 6.06 | 3.90 | 3/3 |
| 10k | 3,251 | SegmentCore | PB | 11.89 | 4.29 | -63.9% | 5.89 | 3.90 | 3/3 |
| 10k | 3,251 | Atlas | MP | 4.72 | 3.71 | -21.5% | 5.22 | 3.90 | 3/3 |
| 10k | 3,251 | Atlas | PB | 9.15 | 3.78 | -58.7% | 5.32 | 3.90 | 3/3 |
| 50k | 4,758 | SegmentCore | MP | 13.36 | 9.33 | -30.2% | 12.39 | 6.06 | 3/3 |
| 50k | 4,758 | SegmentCore | PB | 30.70 | 8.33 | -72.9% | 10.61 | 6.06 | 3/3 |
| 50k | 4,758 | Atlas | MP | 12.68 | 8.47 | -33.2% | 10.02 | 6.06 | 3/3 |
| 50k | 4,758 | Atlas | PB | 22.58 | 8.10 | -64.1% | 9.97 | 6.06 | 3/3 |
| 50k | 16,266 | SegmentCore | MP | 48.71 | 43.20 | -11.3% | 65.55 | 27.92 | 3/3 |
| 50k | 16,266 | SegmentCore | PB | 88.96 | 43.23 | -51.4% | 62.14 | 27.92 | 3/3 |
| 50k | 16,266 | Atlas | MP | 43.83 | 40.08 | -8.6% | 63.59 | 27.92 | 3/3 |
| 50k | 16,266 | Atlas | PB | 70.99 | 36.36 | -48.8% | 58.32 | 27.92 | 3/3 |
| 100k | 9,522 | SegmentCore | MP | 64.48 | 38.21 | -40.7% | 57.51 | 13.20 | 3/3 |
| 100k | 9,522 | SegmentCore | PB | 105.43 | 34.84 | -67.0% | 41.75 | 13.20 | 3/3 |
| 100k | 9,522 | Atlas | MP | 35.74 | 25.17 | -29.6% | 33.20 | 13.20 | 3/3 |
| 100k | 9,522 | Atlas | PB | 65.02 | 25.15 | -61.3% | 41.91 | 13.20 | 3/3 |
| 100k | 32,534 | SegmentCore | MP | 163.52 | 94.21 | -42.4% | 160.39 | 59.08 | 3/3 |
| 100k | 32,534 | SegmentCore | PB | 234.40 | 90.89 | -61.2% | 147.11 | 59.08 | 3/3 |
| 100k | 32,534 | Atlas | MP | 79.81 | 78.99 | -1.0% | 142.74 | 59.08 | 1/3 |
| 100k | 32,534 | Atlas | PB | 136.18 | 73.81 | -45.8% | 126.40 | 59.08 | 3/3 |

Across the 72 combinations of three dataset sizes, two providers, two formats and six searches, 61 had lower median elapsed time, 1 tied and 10 had higher medians. The count gives each shape equal weight and includes changes within timing noise.

### Search cases where the median increased

| Rows | Engine | Format | Operation | Before | After | Time change | Improved pairs |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10k | SegmentCore | MP | Exact ID | 0.0078 | 0.0081 | +3.8% | 1/3 |
| 10k | SegmentCore | PB | Exact ID | 0.0082 | 0.0086 | +4.9% | 0/3 |
| 10k | SegmentCore | PB | Suffix | 0.228 | 0.233 | +2.4% | 2/3 |
| 10k | Atlas | MP | Exact ID | 0.0075 | 0.0078 | +4.0% | 0/3 |
| 10k | Atlas | PB | Exact ID | 0.0082 | 0.0087 | +6.1% | 0/3 |
| 50k | Atlas | MP | Prefix | 5.81 | 5.89 | +1.3% | 1/3 |
| 50k | Atlas | PB | Suffix | 2.67 | 2.83 | +6.0% | 1/3 |
| 100k | Atlas | MP | Exact ID | 0.0080 | 0.0083 | +3.8% | 1/3 |
| 100k | Atlas | MP | Prefix | 11.66 | 11.91 | +2.1% | 1/3 |
| 100k | Atlas | PB | Prefix | 10.55 | 10.92 | +3.5% | 0/3 |

The exact-index differences at 10,000 are below a microsecond. In contrast, the default Atlas Protobuf prefix search at 100,000 was consistently slower in these three pairs. No change to string comparison semantics was made. A prepared physical key read is a separate operation from an indexed exact search.

### Managed allocations for the age range

| Records | Provider | Format | Rows | Before MB | After MB | Allocation change | After p50 range in ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10k | SegmentCore | MP | 948 | 0.910 | 0.857 | -5.8% | 1.04–1.14 |
| 10k | SegmentCore | PB | 948 | 1.23 | 0.754 | -38.8% | 1.02–1.06 |
| 10k | Atlas | MP | 948 | 0.919 | 0.866 | -5.8% | 1.04–1.10 |
| 10k | Atlas | PB | 948 | 1.27 | 0.764 | -39.7% | 1.05–1.12 |
| 50k | SegmentCore | MP | 4,758 | 4.57 | 4.29 | -6.1% | 9.19–9.89 |
| 50k | SegmentCore | PB | 4,758 | 6.20 | 3.78 | -39.1% | 8.27–8.68 |
| 50k | Atlas | MP | 4,758 | 4.60 | 4.33 | -5.8% | 8.40–8.83 |
| 50k | Atlas | PB | 4,758 | 6.35 | 3.82 | -39.9% | 7.24–8.53 |
| 100k | SegmentCore | MP | 9,522 | 9.15 | 8.58 | -6.3% | 37.88–42.81 |
| 100k | SegmentCore | PB | 9,522 | 12.70 | 7.55 | -40.6% | 34.55–34.87 |
| 100k | Atlas | MP | 9,522 | 9.26 | 8.66 | -6.5% | 25.07–25.35 |
| 100k | Atlas | PB | 9,522 | 12.72 | 7.63 | -40.0% | 23.88–29.36 |

MB means one million bytes. The counters measure managed bytes allocated during the call in the client process. They do not measure retained memory, SQLite native allocations or SQL Server's separate process. The final column spans the three measured process medians.

## SQL comparison

The direct adapters and Dapper construct complete records with ID, name, age, role, content and revision. SQL Server with Dapper uses `QueryAsync<GateRecord>` with typed parameters. Query execution, enumeration, object creation, count and a checksum covering all six fields are timed. Full snapshots compare every key and value after seeding, reopening, updating, reopening the update and reopening after deletion. The read paths use the normal adapters. InterfaceDB's update and delete also find the entity and check its revision. SQL executes a primary-key statement without that application revision check.

| Size | Operation | Rows | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10k | Exact ID | 1 | 0.0081 | 0.0086 | 0.0078 | 0.0087 | 0.0989 | 0.0943 | 0.0198 | 0.0222 |
| 10k | Age ≥ 75 | 948 | 1.06 | 1.05 | 1.06 | 1.10 | 1.67 | 1.34 | 1.12 | 1.39 |
| 10k | Student and age ≥ 40 | 3,251 | 4.68 | 4.29 | 3.71 | 3.78 | 4.30 | 3.90 | 3.90 | 4.87 |
| 10k | Prefix | 1,000 | 1.41 | 1.43 | 1.19 | 1.46 | 3.47 | 3.27 | 1.08 | 1.36 |
| 10k | Suffix | 20 | 0.208 | 0.233 | 0.208 | 0.215 | 15.77 | 15.79 | 1.01 | 1.02 |
| 10k | Substring | 39 | 0.127 | 0.143 | 0.136 | 0.152 | 23.70 | 23.70 | 0.898 | 0.909 |
| 50k | Exact ID | 1 | 0.0085 | 0.0086 | 0.0082 | 0.0082 | 0.0846 | 0.0880 | 0.0204 | 0.0235 |
| 50k | Age ≥ 75 | 4,758 | 9.33 | 8.33 | 8.47 | 8.10 | 7.38 | 6.06 | 18.13 | 19.86 |
| 50k | Student and age ≥ 40 | 16,266 | 43.20 | 43.23 | 40.08 | 36.36 | 28.35 | 27.92 | 69.92 | 77.19 |
| 50k | Prefix | 1,000 | 4.85 | 4.92 | 5.89 | 5.45 | 12.61 | 12.50 | 1.10 | 1.44 |
| 50k | Suffix | 96 | 2.66 | 2.75 | 2.70 | 2.83 | 77.85 | 78.61 | 7.74 | 7.74 |
| 50k | Substring | 195 | 0.609 | 0.554 | 0.473 | 0.431 | 118.23 | 117.75 | 7.10 | 7.23 |
| 100k | Exact ID | 1 | 0.0111 | 0.0114 | 0.0083 | 0.0088 | 0.0944 | 0.0963 | 0.0201 | 0.0228 |
| 100k | Age ≥ 75 | 9,522 | 38.21 | 34.84 | 25.17 | 25.15 | 20.25 | 13.20 | 39.29 | 46.46 |
| 100k | Student and age ≥ 40 | 32,534 | 94.21 | 90.89 | 78.99 | 73.81 | 60.06 | 59.08 | 143.91 | 164.44 |
| 100k | Prefix | 1,000 | 9.21 | 10.37 | 11.91 | 10.92 | 24.81 | 24.51 | 1.10 | 1.38 |
| 100k | Suffix | 192 | 6.57 | 6.85 | 6.38 | 6.34 | 157.33 | 157.78 | 16.03 | 16.09 |
| 100k | Substring | 390 | 2.25 | 2.20 | 0.971 | 0.802 | 236.78 | 236.42 | 14.61 | 14.85 |

### How many search medians were lower than the SQL control

| Records | Engine | Codec | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 10k | SegmentCore | MP | 5/6 | 5/6 | 4/6 | 5/6 |
| 10k | SegmentCore | PB | 6/6 | 5/6 | 4/6 | 5/6 |
| 10k | Atlas | MP | 6/6 | 6/6 | 5/6 | 6/6 |
| 10k | Atlas | PB | 6/6 | 6/6 | 5/6 | 5/6 |
| 50k | SegmentCore | MP | 4/6 | 4/6 | 5/6 | 5/6 |
| 50k | SegmentCore | PB | 4/6 | 4/6 | 5/6 | 5/6 |
| 50k | Atlas | MP | 4/6 | 4/6 | 5/6 | 5/6 |
| 50k | Atlas | PB | 4/6 | 4/6 | 5/6 | 5/6 |
| 100k | SegmentCore | MP | 4/6 | 4/6 | 5/6 | 5/6 |
| 100k | SegmentCore | PB | 4/6 | 4/6 | 5/6 | 5/6 |
| 100k | Atlas | MP | 4/6 | 4/6 | 5/6 | 5/6 |
| 100k | Atlas | PB | 4/6 | 4/6 | 5/6 | 5/6 |

SQL has a primary key and indexes for age, role plus age, and name. The SQLite plans are checked for the indexed range and prefix. The default prefix and suffix methods in InterfaceDB are culture-sensitive. InterfaceDB can evaluate stored index values and has a dedicated substring index. SQL has no reverse-text or substring index here. The comparison uses ASCII data. Locale and collation can change both semantics and speed. A covering index or full-text index tailored to a different workload can give different rankings.

### Individual durable inserts

| Operation | Rows | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Insert one | 1 | 3.12 | 3.13 | 3.08 | 3.07 | 0.208 | 0.221 | 3.10 | 3.08 |
| Update | 1 | 3.15 | 3.18 | 3.22 | 3.10 | 0.211 | 0.208 | 3.10 | 3.09 |
| Delete | 1 | 3.16 | 3.19 | 3.21 | 3.11 | 0.197 | 0.203 | 3.10 | 3.09 |

With ExplicitFlush the individual insert medians stayed near 3.1 ms for both formats and both log engines. SQL Server with Dapper took 0.221 ms. A faster serializer alone cannot close that gap. The 2,000-record fixture uses one prefix, independent inserts, ExplicitFlush for the log engines and 120 updates and deletes per adapter. This is a separate workload. The following tables use WriteThrough for the log engines, eight prefixes and grouped seeding. The study leaves durability defaults unchanged. It does not establish power-loss protection.

### Mutations and full-store work compared with the baseline

At 100,000 the 200-record Protobuf seed batches took around one third less time on each log store. The 100k delete medians rose for three of the four combinations, by up to 8.4%. SQL controls also moved across runs. Treat small differences as inconclusive. The following cells show before → after in milliseconds.

| Series | Work | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB |
| --- | ---: | ---: | ---: | ---: | ---: |
| 10k | Seed 200 records | 4.34 → 4.24 | 5.60 → 4.01 | 3.67 → 3.26 | 3.43 → 2.11 |
| 10k | Update | 0.235 → 0.207 | 0.242 → 0.217 | 0.216 → 0.195 | 0.228 → 0.198 |
| 10k | Delete | 0.206 → 0.187 | 0.201 → 0.192 | 0.198 → 0.182 | 0.204 → 0.183 |
| 10k | Verify all records | 20.10 → 19.68 | 32.95 → 15.74 | 19.29 → 15.53 | 32.24 → 16.07 |
| 50k | Seed 200 records | 2.16 → 1.98 | 3.45 → 2.36 | 2.32 → 2.03 | 6.66 → 4.70 |
| 50k | Update | 0.195 → 0.184 | 0.221 → 0.194 | 0.207 → 0.198 | 0.218 → 0.194 |
| 50k | Delete | 0.182 → 0.180 | 0.187 → 0.175 | 0.208 → 0.191 | 0.205 → 0.191 |
| 50k | Verify all records | 106.51 → 98.52 | 197.47 → 94.64 | 125.43 → 103.78 | 188.23 → 98.05 |
| 100k | Seed 200 records | 4.44 → 4.39 | 3.38 → 2.26 | 2.25 → 2.14 | 3.07 → 2.02 |
| 100k | Update | 0.221 → 0.211 | 0.225 → 0.217 | 0.202 → 0.197 | 0.218 → 0.197 |
| 100k | Delete | 0.213 → 0.210 | 0.192 → 0.208 | 0.178 → 0.189 | 0.183 → 0.189 |
| 100k | Verify all records | 425.41 → 242.45 | 585.32 → 250.15 | 229.03 → 222.48 | 375.58 → 212.38 |

### Other operations in the main runs

Known-key reads return the object after preparing its physical key. The SQL controls run an exact query. Existence checks measure membership. Seeding reports elapsed time per 200 records. Full verification includes building and comparing a dictionary. Initialization and reopen have only one sample per process. Reopening SQL connections requires different work from recovering and rebuilding a repository.

#### 10,000 records

| Operation | Rows | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Known key | 1 | 0.0035 | 0.0038 | 0.0032 | 0.0036 | 0.0985 | 0.0939 | 0.0197 | 0.0222 |
| Key exists | 1 | 0.0002 | 0.0002 | 0.0002 | 0.0001 | 0.0951 | 0.0960 | 0.0176 | 0.0186 |
| Seed 200 records | 200 | 4.24 | 4.01 | 3.26 | 2.11 | 21.44 | 40.77 | 5.03 | 5.31 |
| Update | 1 | 0.207 | 0.217 | 0.195 | 0.198 | 0.199 | 0.203 | 3.15 | 3.14 |
| Delete | 1 | 0.187 | 0.192 | 0.182 | 0.183 | 0.202 | 0.202 | 3.15 | 3.11 |
| Verify all records | 10,000 | 19.68 | 15.74 | 15.53 | 16.07 | 15.93 | 9.37 | 9.80 | 12.89 |
| Reopen | 10,000 | 480.17 | 283.52 | 319.15 | 215.02 | 7.12 | 2.88 | 10.87 | 9.54 |

#### 50,000 records

| Operation | Rows | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Known key | 1 | 0.0035 | 0.0037 | 0.0035 | 0.0037 | 0.0863 | 0.0939 | 0.0201 | 0.0231 |
| Key exists | 1 | 0.0001 | 0.0002 | 0.0002 | 0.0002 | 0.0966 | 0.0945 | 0.0176 | 0.0186 |
| Seed 200 records | 200 | 1.98 | 2.36 | 2.03 | 4.70 | 20.51 | 40.98 | 6.11 | 6.44 |
| Update | 1 | 0.184 | 0.194 | 0.198 | 0.194 | 0.222 | 0.203 | 3.16 | 3.24 |
| Delete | 1 | 0.180 | 0.175 | 0.191 | 0.191 | 0.203 | 0.205 | 3.15 | 3.23 |
| Verify all records | 50,000 | 98.52 | 94.64 | 103.78 | 98.05 | 88.22 | 81.30 | 68.60 | 91.59 |
| Reopen | 50,000 | 862.17 | 1,078.70 | 905.65 | 1,461.47 | 6.98 | 6.82 | 14.98 | 16.32 |

#### 100,000 records

| Operation | Rows | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Known key | 1 | 0.0054 | 0.0058 | 0.0033 | 0.0037 | 0.0954 | 0.0938 | 0.0198 | 0.0226 |
| Key exists | 1 | 0.0002 | 0.0002 | 0.0002 | 0.0001 | 0.115 | 0.0918 | 0.0175 | 0.0186 |
| Seed 200 records | 200 | 4.39 | 2.26 | 2.14 | 2.02 | 20.71 | 40.78 | 6.79 | 7.11 |
| Update | 1 | 0.211 | 0.217 | 0.197 | 0.197 | 0.225 | 0.210 | 3.22 | 3.16 |
| Delete | 1 | 0.210 | 0.208 | 0.189 | 0.189 | 0.213 | 0.212 | 3.17 | 3.11 |
| Verify all records | 100,000 | 242.45 | 250.15 | 222.48 | 212.38 | 177.14 | 173.13 | 133.37 | 184.45 |
| Reopen | 100,000 | 2,665.11 | 1,827.94 | 1,776.60 | 1,794.44 | 7.12 | 3.01 | 16.47 | 17.38 |

## Data and index footprint

| Provider | Rows remaining | MessagePack MB | Protobuf MB | Size change |
| --- | ---: | ---: | ---: | ---: |
| File | 3,880 | 1.05 | 0.623 | -40.7% |
| SegmentCore | 9,800 | 11.04 | 8.84 | -19.9% |
| Atlas | 9,800 | 7.86 | 6.76 | -14.0% |
| SegmentCore | 49,800 | 37.82 | 32.40 | -14.3% |
| Atlas | 49,800 | 39.12 | 33.70 | -13.9% |
| SegmentCore | 99,800 | 80.40 | 69.58 | -13.5% |
| Atlas | 99,800 | 78.20 | 67.38 | -13.8% |

These logical file lengths cover the files present after mutations and reopening. File system allocation units can make actual space usage much larger for individual small files. File uses its own 4,000-row fixture. The main SegmentCore and Atlas fixtures finish with 200 fewer records. Protobuf saved approximately 13–14% of the final log-store footprint at 100,000. Direct SQLite's database and side files occupied about 19 MB in that fixture. The runner does not collect comparable SQL Server file sizes.

## Additional workloads

Each of the following comparisons has two processes per build except the persistent TLS connection, which has four. These are independent fixtures. The before and after columns use the same unit on each row.

### File at 4,000 records

| Series | Work | Format | Rows | Before | After | Time change | After p95 | After B/call |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| File · 4,000 | Exact ID | File MP | 1 | 0.0910 | 0.0853 | -6.2% | 0.178 | 6,626 |
| File · 4,000 | Exact ID | File PB | 1 | 0.0903 | 0.0882 | -2.4% | 0.170 | 6,576 |
| File · 4,000 | Age ≥ 75 | File MP | 378 | 7.15 | 7.06 | -1.3% | 9.64 | 998,814 |
| File · 4,000 | Age ≥ 75 | File PB | 378 | 7.43 | 6.93 | -6.8% | 9.15 | 958,098 |
| File · 4,000 | Student and age ≥ 40 | File MP | 1,296 | 25.09 | 24.70 | -1.6% | 27.94 | 3,531,830 |
| File · 4,000 | Student and age ≥ 40 | File PB | 1,296 | 25.90 | 24.56 | -5.2% | 27.99 | 3,391,933 |
| File · 4,000 | Known key | File MP | 1 | 0.0714 | 0.0694 | -2.9% | 0.0774 | 2,616 |
| File · 4,000 | Known key | File PB | 1 | 0.0728 | 0.0703 | -3.4% | 0.0774 | 2,512 |
| File · 4,000 | Update | File MP | 1 | 5.72 | 5.28 | -7.8% | 5.55 | 16,568 |
| File · 4,000 | Update | File PB | 1 | 5.66 | 5.13 | -9.3% | 5.60 | 17,301 |
| File · 4,000 | Delete | File MP | 1 | 1.90 | 1.71 | -9.8% | 1.91 | 14,581 |
| File · 4,000 | Delete | File PB | 1 | 1.87 | 1.70 | -9.1% | 1.86 | 15,428 |

File publishes individual files durably. File reads improved less than the two log stores. The small format differences overlap enough that this fixture alone would not justify migrating an existing File store.

### Retained caches at 10,000 records

Each cell is before → after in milliseconds. The harness keeps references alive so both modes can serve hot cache hits. Weak references may be collected under normal workloads. Callers still receive detached values. Edits only become visible to another reader after a successful save.

#### StrongObject

| Series | Work | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB |
| --- | ---: | ---: | ---: | ---: | ---: |
| cache | Known key | 0.0011 → 0.0009 | 0.0014 → 0.0013 | 0.0010 → 0.0009 | 0.0013 → 0.0012 |
| cache | Exact ID | 0.0047 → 0.0052 | 0.0050 → 0.0051 | 0.0047 → 0.0047 | 0.0049 → 0.0050 |
| cache | Age ≥ 75 | 0.639 → 0.610 | 1.36 → 0.601 | 0.622 → 0.620 | 1.36 → 0.598 |
| cache | Student and age ≥ 40 | 3.71 → 3.52 | 8.38 → 2.91 | 3.46 → 2.97 | 8.35 → 2.75 |

#### WeakObject

| Series | Work | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB |
| --- | ---: | ---: | ---: | ---: | ---: |
| cache | Known key | 0.0009 → 0.0009 | 0.0014 → 0.0012 | 0.0010 → 0.0010 | 0.0014 → 0.0013 |
| cache | Exact ID | 0.0048 → 0.0047 | 0.0048 → 0.0050 | 0.0049 → 0.0049 | 0.0049 → 0.0054 |
| cache | Age ≥ 75 | 0.629 → 0.627 | 1.39 → 0.598 | 0.639 → 0.627 | 1.39 → 0.650 |
| cache | Student and age ≥ 40 | 2.91 → 2.72 | 6.02 → 2.66 | 2.70 → 2.67 | 5.75 → 2.71 |

### Four simultaneous readers at 10,000 records

| Series | Work | Format | Rows | Before | After | Time change | After p95 | After B/call |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Four readers | Age ≥ 75 × 4 | SegmentCore MP | 3,792 | 1.97 | 2.01 | +2.0% | 5.55 | 3,685,646 |
| Four readers | Age ≥ 75 × 4 | SegmentCore PB | 3,792 | 5.54 | 1.64 | -70.4% | 5.18 | 3,128,040 |
| Four readers | Age ≥ 75 × 4 | Atlas MP | 3,792 | 1.89 | 1.81 | -4.1% | 4.26 | 3,491,140 |
| Four readers | Age ≥ 75 × 4 | Atlas PB | 3,792 | 4.63 | 1.78 | -61.5% | 4.12 | 3,140,385 |
| Four readers | Student and age ≥ 40 × 4 | SegmentCore MP | 13,004 | 12.81 | 12.48 | -2.5% | 20.64 | 12,650,386 |
| Four readers | Student and age ≥ 40 × 4 | SegmentCore PB | 13,004 | 27.37 | 9.89 | -63.9% | 16.08 | 11,268,814 |
| Four readers | Student and age ≥ 40 × 4 | Atlas MP | 13,004 | 11.62 | 10.48 | -9.8% | 21.59 | 12,789,732 |
| Four readers | Student and age ≥ 40 × 4 | Atlas PB | 13,004 | 24.76 | 9.88 | -60.1% | 18.56 | 11,406,037 |

Each sample includes scheduling and completing four verified queries on a single repository. Row counts and allocation measurements cover the entire group. No concurrent SQL claim follows from this test.

### Established mutual TLS connection

The following table uses **microseconds**. It compares the same encoded store accessed directly and over an established loopback TCP session. Both versions keep MessagePack command framing. Only the stored envelope varies.

| Series | Work | Format | Rows | Before | After | Time change | After p95 | After B/call |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Encoded TLS | Local read · object | Encoded store MP | 1 | 4.40 | 4.30 | -2.3% | 5.05 | 1,096 |
| Encoded TLS | Local read · object | Encoded store PB | 1 | 4.65 | 4.45 | -4.3% | 5.10 | 981 |
| Encoded TLS | TLS read · object | Encoded store MP | 1 | 61.00 | 59.20 | -3.0% | 78.90 | 5,574 |
| Encoded TLS | TLS read · object | Encoded store PB | 1 | 62.50 | 61.65 | -1.4% | 69.20 | 5,112 |
| Encoded TLS | Local page · 128 objects | Encoded store MP | 128 | 1,657.75 | 1,482.75 | -10.6% | 2,872.20 | 270,210 |
| Encoded TLS | Local page · 128 objects | Encoded store PB | 128 | 1,328.55 | 1,674.40 | +26.0% | 2,896.70 | 255,617 |
| Encoded TLS | TLS page · 128 objects | Encoded store MP | 128 | 585.85 | 575.60 | -1.7% | 647.65 | 243,187 |
| Encoded TLS | TLS page · 128 objects | Encoded store PB | 128 | 588.95 | 560.95 | -4.8% | 616.45 | 183,742 |
| Encoded TLS | TLS replace | Encoded store MP | 1 | 1,428.05 | 1,404.75 | -1.6% | 1,957.40 | 781,324 |
| Encoded TLS | TLS replace | Encoded store PB | 1 | 1,481.10 | 1,404.15 | -5.2% | 2,026.10 | 780,631 |

### Typed TCP repository

The following table returns to **milliseconds**. A 512-record SegmentCore store uses loopback TLS, signed JWTs and subject isolation. Ordinary typed queries include session setup and snapshot work. Incremental synchronization uses a cursor. Neither format had a clear, consistent advantage on this path. A WAN or a real token renewal service adds different costs.

| Series | Work | Format | Rows | Before | After | Time change | After p95 | After B/call |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Typed TCP | Exact ID | TcpRepository MP | 1 | 15.25 | 15.27 | +0.1% | 18.72 | 2,770,844 |
| Typed TCP | Exact ID | TcpRepository PB | 1 | 15.21 | 15.35 | +0.9% | 18.30 | 2,543,480 |
| Typed TCP | Age ≥ 75 | TcpRepository MP | 48 | 15.62 | 15.70 | +0.6% | 16.60 | 2,777,535 |
| Typed TCP | Age ≥ 75 | TcpRepository PB | 48 | 15.47 | 15.21 | -1.7% | 17.24 | 2,553,302 |
| Typed TCP | Save existing | TcpRepository MP | 1 | 17.38 | 17.68 | +1.7% | 21.84 | 3,212,199 |
| Typed TCP | Save existing | TcpRepository PB | 1 | 17.69 | 17.55 | -0.8% | 21.16 | 2,998,904 |
| Typed TCP | No changes | TcpRepository MP | 0 | 3.03 | 3.02 | -0.2% | 3.49 | 343,239 |
| Typed TCP | No changes | TcpRepository PB | 0 | 3.04 | 3.12 | +2.6% | 3.45 | 343,244 |
| Typed TCP | One changed key | TcpRepository MP | 1 | 6.40 | 6.36 | -0.7% | 6.98 | 468,649 |
| Typed TCP | One changed key | TcpRepository PB | 1 | 6.59 | 6.66 | +1.1% | 7.38 | 468,358 |

### Server GC and retained objects at 50,000 records

| Operation | Object cache | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Age ≥ 75 | MetadataOnly | 8.50 | 8.08 | 7.75 | 7.23 | 6.34 |
| Age ≥ 75 | StrongObject | 3.82 | 3.24 | 3.53 | 3.26 | — |
| Student and age ≥ 40 | MetadataOnly | 30.31 | 29.44 | 24.51 | 23.70 | 18.77 |
| Student and age ≥ 40 | StrongObject | 19.83 | 17.67 | 17.38 | 16.22 | — |
| Prefix | MetadataOnly | 4.61 | 4.11 | 4.44 | 5.80 | 12.65 |
| Prefix | StrongObject | 4.96 | 4.45 | 4.85 | 3.75 | — |
| Ordinal prefix | MetadataOnly | 1.06 | 0.955 | 1.03 | 1.05 | — |
| Ordinal prefix | StrongObject | 0.625 | 0.637 | 0.675 | 0.705 | — |
| Suffix | MetadataOnly | 2.66 | 2.41 | 2.42 | 2.70 | 78.62 |
| Suffix | StrongObject | 2.05 | 1.93 | 2.21 | 1.60 | — |
| Ordinal suffix | MetadataOnly | 0.437 | 0.371 | 0.336 | 0.303 | — |
| Ordinal suffix | StrongObject | 0.112 | 0.136 | 0.115 | 0.141 | — |

This is a separate candidate-only experiment in two processes with server GC and four requested heaps. All client adapters share those settings. SQL Server runs separately. The strong cache intentionally retains all objects. Peak working set across the mixed process was 2,378.28–2,686.41 MB. The corresponding range in the regular 50,000-record processes was 581.46–624.25 MB. These processes ran different workloads and cannot isolate a memory cost per cache or property. No GC or cache defaults were changed. Ordinal string comparisons are opt-in because they can change search results.

### Hot reads at 100,000 records

**The cache helped, and the garbage collector setting mattered.** With StrongObject and workstation GC, all four InterfaceDB range medians stayed above SQL Server with Dapper. With StrongObject and four server GC heaps, all four were lower. The 32,534-object result was less consistent. Atlas Protobuf's median was 35.99 ms against 37.84 ms for Dapper, but its median process p95 was 145.22 ms against Dapper's 64.92 ms. With 16 samples, each p95 here is the slowest call in that process. Do not assume this configuration always wins.

Both series used the same 100,000-row query-only fixture. The first table uses workstation garbage collection (GC). The second table uses server GC with four requested heaps. Each table summarizes two processes in opposite engine order.

#### Workstation GC

| Operation | Rows | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact ID | 1 | 0.0055 | 0.0060 | 0.0060 | 0.0057 | 0.0927 | 0.0998 | 0.0200 | 0.0231 |
| Age ≥ 75 | 9,522 | 19.25 | 19.03 | 23.21 | 19.55 | 19.82 | 13.52 | 38.47 | 42.91 |
| Student and age ≥ 40 | 32,534 | 71.70 | 66.40 | 66.61 | 65.00 | 59.98 | 53.72 | 144.08 | 161.17 |
| Prefix | 1,000 | 9.89 | 9.66 | 11.87 | 12.81 | 24.71 | 24.56 | 1.10 | 1.40 |
| Suffix | 192 | 6.37 | 5.71 | 6.63 | 6.91 | 156.93 | 158.50 | 15.86 | 15.99 |
| Substring | 390 | 0.367 | 0.348 | 0.350 | 0.368 | 237.45 | 238.09 | 14.53 | 14.73 |
| Known key | 1 | 0.0011 | 0.0013 | 0.0011 | 0.0012 | 0.0950 | 0.0928 | 0.0200 | 0.0228 |

#### Server GC

| Operation | Rows | SegmentCore MP | SegmentCore PB | Atlas MP | Atlas PB | SQL Server | SQL Server Dapper | SQLite | SQLite Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact ID | 1 | 0.0053 | 0.0063 | 0.0059 | 0.0052 | 0.0943 | 0.0998 | 0.0207 | 0.0231 |
| Age ≥ 75 | 9,522 | 9.65 | 8.90 | 9.55 | 7.95 | 15.36 | 12.98 | 37.95 | 41.03 |
| Student and age ≥ 40 | 32,534 | 44.30 | 41.28 | 37.53 | 35.99 | 42.72 | 37.84 | 134.63 | 145.07 |
| Prefix | 1,000 | 15.21 | 17.43 | 12.80 | 15.11 | 13.97 | 24.58 | 1.09 | 1.39 |
| Suffix | 192 | 8.38 | 9.16 | 6.90 | 8.09 | 157.32 | 157.50 | 15.94 | 15.94 |
| Substring | 390 | 0.385 | 0.372 | 0.359 | 0.340 | 237.59 | 236.14 | 14.81 | 14.82 |
| Known key | 1 | 0.0011 | 0.0012 | 0.0011 | 0.0012 | 0.0924 | 0.102 | 0.0202 | 0.0224 |

SQL retained its normal cache and connection settings. The peak working set of the whole client process was 1,357.20–1,365.88 MB with workstation GC and 2,958.85–3,069.08 MB with server GC. The regular 100,000-record processes peaked at 949.70–1,235.99 MB. The regular run also includes mutations and full snapshot timings. No part of this comparison grants shared mutable access to a cached object.

## Reproduction and limits

- Machine configured with an AMD Ryzen 9 3950X, 32 logical processors, Windows 10 build 19045, .NET 10.0.14 Release, SQLite 3.53.4 and local SQL Server Developer 16.0.1000.6. No OS file cache eviction. No competing builds or other benchmark runs were scheduled during measurements.
- The main matrix ran three processes per build per size. The 10k, 50k and 100k series used 60, 24 and 15 measurements per query after 4,800, 4,200 and 3,000 ms of warm-up per adapter respectively, plus five query-specific warm-ups. Data used eight alternating key prefixes and 200-row seed batches. Each full run included 200 updates and deletes per adapter. The earlier December 10k comparison used a different layout and flush setting.
- The first two pairs ran in opposite engine orders. The third pair used the identical final benchmark executable with each set of provider libraries. The independent control below shows its results. External serializer and SQL packages were the same. The SQL code is unchanged across the before and after labels. Differences in SQL timing indicate machine and process variation.
- p50 and p95 are medians of within-process nearest-rank percentiles. The p95 at 15 samples is the maximum in that process. Small differences and overlapping ranges are inconclusive. No slow process was discarded.
- SegmentCore used four stripes and automatic index selection. Both log engines used the mutation WAL. SQLite used WAL with synchronous FULL and kept connections open. SQL Server used connection pooling with delayed durability disabled. Repository indexing and conflict checks were active. Background maintenance, watchers, notifications and telemetry were disabled in the repository fixture.
- This is a local, warm-cache developer benchmark. It does not establish mobile or network performance, physical power-loss behavior, production capacity, or performance outside the datasets measured.

### Same executable control for the age range

| Size | Provider | Format | Baseline | Candidate | Time change |
| --- | ---: | ---: | ---: | ---: | ---: |
| 10k | SegmentCore | MP | 1.19 | 1.04 | -12.4% |
| 10k | SegmentCore | PB | 3.00 | 1.06 | -64.7% |
| 10k | Atlas | MP | 1.12 | 1.04 | -7.2% |
| 10k | Atlas | PB | 2.91 | 1.05 | -63.8% |
| 50k | SegmentCore | MP | 12.34 | 9.89 | -19.9% |
| 50k | SegmentCore | PB | 28.29 | 8.68 | -69.3% |
| 50k | Atlas | MP | 11.06 | 8.40 | -24.1% |
| 50k | Atlas | PB | 20.38 | 7.24 | -64.5% |
| 100k | SegmentCore | MP | 61.75 | 37.88 | -38.7% |
| 100k | SegmentCore | PB | 103.83 | 34.55 | -66.7% |
| 100k | Atlas | MP | 35.10 | 25.07 | -28.6% |
| 100k | Atlas | PB | 64.71 | 29.36 | -54.6% |

### Verification

1,825 passed · 13 skipped · 0 failed across the registered Windows test projects. The 13 skips covered Unix permissions, directory links and case sensitivity on this host. All 50 integration checks, five Protobuf fixtures run against the baseline, the materialization self-test and the 2,100-record SegmentCore pilot with backup and restore passed. The public source check covered 44 projects. See the benchmark project’s `ProductionGate/SQL_COMPARISON.md` for commands. This is development evidence for the tested configuration.
