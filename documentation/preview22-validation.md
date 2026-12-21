# Preview.22 validation and publication

[Install InterfaceDB 1.0.0-preview.22](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.22) · [Upgrade guide](preview22-release-notes.md) · [Performance measurements](radixforge-sql-20261221.md)

NuGet.org listed all **18 MIT packages** for `1.0.0-preview.22`. The catalog records
publication on 21 December 2026 between **15:40:02.593** and **15:40:05.820** UTC.
We verified all 18 gallery pages by 16:06 UTC and a clean restore by 16:08 UTC.
The [release tag](https://github.com/ToolMaker/InterfaceDB/tree/v1.0.0-preview.22)
and all 18 signed packages identify
[`dee26a5b57fca30aeb650b6bd091b004261a2884`](https://github.com/ToolMaker/InterfaceDB/commit/dee26a5b57fca30aeb650b6bd091b004261a2884).

The packages target .NET 10. Update the InterfaceDB packages you use together.
`InterfaceDB.Core` now references [RadixForge 1.2.0](https://www.nuget.org/packages/RadixForge/1.2.0).
No storage migration is required from preview.21. The measured gains were largest
for replacing indexed records in large batches. Some smaller batches slowed down.
See the [comparison with SQLite and SQL Server](radixforge-sql-20261221.md) for workloads and limits.

## Release checks

[Windows and Linux CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/50829530627)
ran before the [NuGet workflow](https://github.com/ToolMaker/InterfaceDB/actions/runs/50834258240).
Each row is a separate run. The same cases run in multiple environments.

| Environment | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| [Windows CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/50829530627/job/156872855659) | 2,349 | 0 | 11 |
| [Linux CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/50829530627/job/156872854929) | 2,353 | 0 | 7 |
| [Linux Docker and Keycloak acceptance](https://github.com/ToolMaker/InterfaceDB/actions/runs/50834258240/job/156889259844) | 19 | 0 | 0 |
| [Linux publication](https://github.com/ToolMaker/InterfaceDB/actions/runs/50834258240/job/156891699084) | 2,353 | 0 | 7 |
| Windows source, all 14 standard projects | 2,345 | 0 | 15 |
| Windows, local candidate packages | 2,314 | 0 | 15 |
| Windows, signed NuGet.org packages | 2,314 | 0 | 15 |
| Local Docker and Keycloak checks | 19 | 0 | 0 |

The standard suites discovered 2,360 cases on each CI platform.
Every case passed on at least one platform.
The local Windows skips covered nine Unix-specific checks, two checks that need
a case-sensitive volume and four that require permission to create links.
The separate container job ran all three acceptance projects before the publish job.

The Windows source build used .NET SDK 10.0.403 and completed with zero warnings
and zero errors. The NuGet audit found no known vulnerabilities in direct
or transitive packages across 55 projects.
The public source, inventory, version and package checks passed. The release ran
the full inventory independently of [local test selection](../CONTRIBUTING.md#local-verification).

For each package run we built the tests in a separate directory with a fresh package cache,
substituting exact package versions for the runtime project references. Studio and the
sample hosts were built from source against those packages. The analyzer suite runs
only in the source build. All 2,329 shared test outcomes matched across the local
source, candidate and signed builds. All three runs also passed the 50 integration checks.

## Compatibility with preview.21

- **Public APIs.** APICompat 10.0.403 compared all 18 packages against their signed
  preview.21 counterparts in strict baseline mode with parameter-name checks.
  Both candidate and signed package comparisons reported zero breaking changes.
- **Existing stores.** Separate .NET 10 consumers created and edited records across
  versions in both directions. The test initialized each reopened repository, used
  two records sharing the same long Unicode value, changed one and verified both
  in a new process. File, SegmentCore and Atlas preserved the expected exact,
  prefix, suffix and substring matches, revisions and notification counts.
- **Encrypted data.** The same cross-version checks used whole-record and field
  encryption with both MessagePack and Protobuf on all three providers. Unsaved
  edits stayed private, null fields survived and stale writes were rejected.
  A separate run kept the application DLL compiled against preview.21, updated
  the runtime dependencies and manifest, and verified the edits with both builds.
- **TCP.** All 14 sample-host cases passed with a preview.21 client and preview.22
  host, then again with the versions reversed. They cover certificate login,
  native accounts, persisted data, host restarts, contract descriptions,
  record access and rejection of invalid configurations.

These checks used synthetic data on Windows. Mobile devices,
cloud deployment and physical power loss remain outside this test matrix.

## Storage and package verification

The SegmentCore validator reopened stores written with preview.20 and preview.21.
Both retained two entries at checkpoint generation 3 through backup and restore.
The separate SegmentCore pilot verified 2,100 restored records. Strict conversion
verified an encrypted record on each durable provider. The materialization,
repository smoke, storage review and relationship sample checks passed.

For every package we checked the public NuGet registration, repository signature,
owner, source commit, package contents and dependency versions.
The signed packages matched the candidate dependency lists, assembly paths,
release notes, schema, READMEs and license text after normalizing line endings.
The only dependency changes since preview.21 were the coordinated InterfaceDB
version numbers and the RadixForge update. The downloaded archives matched
the sizes and SHA-512 digests in the NuGet catalog. A fresh restore
using only NuGet.org matched all 18 archive hashes and the RadixForge 1.2.0 release.

## Signed archive hashes

| NuGet package | SHA-256 |
| --- | --- |
| [InterfaceDB](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.22) | `3C5BBE5F11DD7C0EBE6906AA4A00D06D5DD85BF7A5B9EF4C6222F53B5A8E84F0` |
| [InterfaceDB.Authentication](https://www.nuget.org/packages/InterfaceDB.Authentication/1.0.0-preview.22) | `A7C5BAA9937CF7C56BD9C0197309D95FB59B487B79E21B9B94BA12950CF1F85E` |
| [InterfaceDB.ConflictResolution](https://www.nuget.org/packages/InterfaceDB.ConflictResolution/1.0.0-preview.22) | `6988F351877335D0BD23DBB397109B4795213E14C9EB71458614288DB8A305D8` |
| [InterfaceDB.Core](https://www.nuget.org/packages/InterfaceDB.Core/1.0.0-preview.22) | `DA728A1E02D445D16D16FA68FAC07DBD261F7FDEAF3F76DDF1D8BD287B9BA2E3` |
| [InterfaceDB.Core.Abstractions](https://www.nuget.org/packages/InterfaceDB.Core.Abstractions/1.0.0-preview.22) | `0B426A6E306E12781EB7B4939C83BB54D34E0D20E8FD19F9FF923EEDF062D7B9` |
| [InterfaceDB.Networking](https://www.nuget.org/packages/InterfaceDB.Networking/1.0.0-preview.22) | `B9ED131F17133CA76E1E2C671F20F4BC1C26B2C6A3CE3B859CEB09C6D94D88FB` |
| [InterfaceDB.Networking.DynamicServers](https://www.nuget.org/packages/InterfaceDB.Networking.DynamicServers/1.0.0-preview.22) | `304DD06BF72332FA9CD162A601694ABC1EE03734CD3ED9523DFBBB103FDA77B9` |
| [InterfaceDB.Networking.P2P](https://www.nuget.org/packages/InterfaceDB.Networking.P2P/1.0.0-preview.22) | `8420CCFDB9C7892DE1E52E252A87F7AF5A4F4C3700EB9C0B404A7155C272938F` |
| [InterfaceDB.Repositories](https://www.nuget.org/packages/InterfaceDB.Repositories/1.0.0-preview.22) | `0D00F368123704C28A282FD7BD065433509D09778E800F6C84875D8D7B722896` |
| [InterfaceDB.Serialization.Protobuf](https://www.nuget.org/packages/InterfaceDB.Serialization.Protobuf/1.0.0-preview.22) | `AFF42DE33C49BD8C11B8A6F1D0119062B2A1BB693966A7A18064BF2585CEB1B0` |
| [InterfaceDB.Storage.Abstractions](https://www.nuget.org/packages/InterfaceDB.Storage.Abstractions/1.0.0-preview.22) | `61CF27BD7C18CD9E19BC554505A4C65B6BC9B759B24A8D728412A6D70E03FC64` |
| [InterfaceDB.Storage.Atlas](https://www.nuget.org/packages/InterfaceDB.Storage.Atlas/1.0.0-preview.22) | `2AB923311BD8FCD0C9DDF00886C130A1EB4D3748AD985789DEA5E14BDA8D2D74` |
| [InterfaceDB.Storage.File](https://www.nuget.org/packages/InterfaceDB.Storage.File/1.0.0-preview.22) | `3991CEC876FA14025C57293972394D852F2EAAFC6DB70FF399FC98477F827DBB` |
| [InterfaceDB.Storage.Memory](https://www.nuget.org/packages/InterfaceDB.Storage.Memory/1.0.0-preview.22) | `E38DAD1BFE59BF5E3CFC90F0EFB9C60675F54216064709E778306B04C29D1E04` |
| [InterfaceDB.Storage.SegmentCore](https://www.nuget.org/packages/InterfaceDB.Storage.SegmentCore/1.0.0-preview.22) | `5973A2023956101861F6FC53450B7DD8FAAB2AE4DB7E970637E9240A03B68F41` |
| [InterfaceDB.Transport](https://www.nuget.org/packages/InterfaceDB.Transport/1.0.0-preview.22) | `4EEAF0EA6C810AFF687AB4FBB3F2954D0AF3CD7F7F03F29D5324DEC7B3C28B45` |
| [InterfaceDB.Transport.Atlas](https://www.nuget.org/packages/InterfaceDB.Transport.Atlas/1.0.0-preview.22) | `AA8E262030489B2D11CA6C16ED5616A51AD121726599CB37B921CF0E89995923` |
| [InterfaceDB.Transport.Repositories](https://www.nuget.org/packages/InterfaceDB.Transport.Repositories/1.0.0-preview.22) | `33B520E394E249137D82CE964B9F23BE9C04FDF677C255BF917AD1295D77CF25` |
