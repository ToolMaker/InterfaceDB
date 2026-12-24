# Preview.23 verification and publication

[Install InterfaceDB 1.0.0-preview.23](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.23) · [Upgrade guide](preview23-release-notes.md) · [Index guide](indexes.md) · [Network comparison](tcp-comparison-20261224.md)

NuGet.org listed **all 18 MIT packages** for `1.0.0-preview.23`. Its catalog records
publication on 24 December 2026 from 19:36:43.067 to 19:36:48.003 UTC. Every signed package identifies
[`0d44d7c649c04b94aad2b74f754d0c5c484eaa66`](https://github.com/ToolMaker/InterfaceDB/commit/0d44d7c649c04b94aad2b74f754d0c5c484eaa66),
the commit at [`v1.0.0-preview.23`](https://github.com/ToolMaker/InterfaceDB/tree/v1.0.0-preview.23).
All 18 gallery pages displayed the exact version and linked to the release notes.

**Upgrade protected TCP clients and hosts together.** Rebuild applications and
extensions against the same preview. The packages still target .NET 10 and use
RadixForge 1.2.0. The [upgrade guide](preview23-release-notes.md#upgrade-from-preview22)
covers pending edits, host signing keys, identity setters and rollback. Follow the
[package README clarification](preview23-release-notes.md#package-readme-clarification)
if an older paragraph on NuGet refers to preview.15 or links to preview.17.

## What passed

The [source checks](https://github.com/ToolMaker/InterfaceDB/actions/runs/51648023961)
ran before the [publication workflow](https://github.com/ToolMaker/InterfaceDB/actions/runs/51652281968).
The same tests run in several environments. Read each row separately.

| Test run | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Windows source | 2,741 | 0 | 15 |
| Clean local packages on Windows | 2,710 | 0 | 15 |
| Signed NuGet.org packages on Windows | 2,710 | 0 | 15 |
| Local Docker and Keycloak | 19 | 0 | 0 |
| [Windows CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/51648023961/job/159646732930) | 2,745 | 0 | 11 |
| [Linux CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/51648023961/job/159646733221) | 2,745 | 0 | 11 |
| [Publication, Docker and Keycloak](https://github.com/ToolMaker/InterfaceDB/actions/runs/51652281968/job/159660993505) | 19 | 0 | 0 |
| [Publication, Linux](https://github.com/ToolMaker/InterfaceDB/actions/runs/51652281968/job/159662180079) | 2,745 | 0 | 11 |

The Windows and Linux CI jobs ran the same 14 standard projects. Each case skipped
on one system passed on the other. The Linux jobs skipped 11 Windows-specific cases.
The local Windows runs skipped 15 cases involving Unix permissions, file types,
directory links and case-sensitive paths. We ran those 15 cases again as a
non-root Linux user against both sets of packages. Each run passed all 15.
The three container projects exercised the two Keycloak suites and Docker transport.

The initial [Windows CI run](https://github.com/ToolMaker/InterfaceDB/actions/runs/51644853221)
caught a transient sharing conflict while a TCP host reopened a recovered segment
after process loss. The [fix](https://github.com/ToolMaker/InterfaceDB/commit/0d44d7c649c04b94aad2b74f754d0c5c484eaa66)
bounds retries to that Windows file-open failure and rechecks the file before using
the recovered offset. The affected-test run passed 123 cases. The original crash
test passed six further runs. Four focused tests passed three further runs each,
including persistent denial, cancellation and changed file length.

## Consumers and upgrades

- **Clean installs.** We restored the candidate and the signed NuGet.org packages
  into separate empty caches and checked the archive hashes. Thirteen projects
  used exact package references for the published runtime libraries. The analyzer
  suite ran in the source build. All 2,725 shared outcomes matched by project and
  test name across Windows source, candidate and signed package runs. All three
  also passed the 50 integration checks.
- **API surface.** APICompat 10.0.403 compared all 18 packages with their signed
  preview.22 counterparts, including parameter names. It reported the
  [six documented setter changes](preview23-release-notes.md#read-only-record-identity).
  Strict comparison of the local preview.23 packages with the signed ones found no
  public API differences. Code that directly invoked removed setters needs changes.
- **Existing stores.** Separate consumers created stores in each version, edited
  one of two records in the other version and reopened in both. File, SegmentCore
  and Atlas preserved Unicode searches, record revisions and notification counts.
  Whole-record and field encryption passed with both MessagePack and Protobuf,
  including nulls, unsaved edits and stale writes. A separate fixture kept its
  preview.22 application DLL and used the new runtime dependencies. It used the
  ordinary repository API without invoking the old setters.
- **Mixed TCP versions.** Four cases passed in each direction for preview.22 and
  preview.23. These covered certificate login with and without contract discovery,
  native password persistence across restart and the expected `IncompatibleManifest`
  refusal for mismatched protected protocols. Opaque peer compatibility does not
  imply protected protocol compatibility.
- **Index changes.** We ran the [Getting Started](getting-started.md) examples
  with default, explicit, keyed and durable registrations. We exercised the
  [index guide](indexes.md) across File, Memory, SegmentCore and Atlas. SegmentCore
  and Atlas ran both with and without a restart catalog. A separate
  [mode change](indexes.md#change-an-index-on-an-existing-store) added suffix and
  substring lookups, reopened, and reverted to the string defaults on all three
  disk providers. Queries returned the same objects and the IDs and revisions stayed
  unchanged. A [keyed DI example](indexes.md#use-the-same-interface-in-two-databases)
  verified independent lookup results for the same name in two stores using the
  same contract. The TCP tests also covered a wrong dataset, scope or key, stale copies,
  missing history and failed storage reads.
- **Setup examples.** Separate .NET 10 applications used the signed packages in
  the installation guides. The File and SegmentCore examples returned the three
  concrete types, John by department and Jane by indexed search. The transport
  example exercised the token adapter with a synthetic token. The container
  tests covered authentication with Keycloak.

## Storage and package checks

A preview.22 SegmentCore backup and restore preserved two entries and checkpoint
generation 3. The separate quick SegmentCore pilot verified 2,100 restored records.
Strict offline conversion verified one encrypted record on each durable provider.
The materialization check, repository smoke tests and benchmark builds passed.
[Performance figures](tcp-comparison-20261224.md) come from the separate development
benchmark. The release checks verify correctness and make no new latency claims.

The local Release build used .NET SDK 10.0.403 with zero warnings and errors.
The dependency audit reported no known vulnerabilities across the 55 solution
projects at the time of release. The source and package boundary checks passed.
For each NuGet download we checked the repository signature, owner, catalog SHA-512,
size, source commit, MIT license, README, assembly and dependencies. The Protobuf
schema matched preview.22. The signed package set matched the candidate package
inventory and metadata.

The Windows and Linux builds have different debug paths and module IDs. Their DLLs
differ at the byte level. We compared all 19,560 managed method bodies, including
exception handling, across the 18 assemblies and found no differences. Initialized
field data also matched. Metadata matched after normalizing the module ID and the
base address of initialized field data.

The tests used synthetic data. Mobile devices, a live deployment and physical
power loss remain outside this release matrix. See the [remaining work](roadmaps.md#remaining-work).

## Signed archive hashes

These are SHA-256 hashes of the `.nupkg` files downloaded from NuGet.org.

| NuGet package | Bytes | SHA-256 |
| --- | ---: | --- |
| [InterfaceDB](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.23) | 530,262 | `26a234daab4d8ad7e1a975a59e11677fe904f1efce09ac0f336ddba042a5412e` |
| [InterfaceDB.Authentication](https://www.nuget.org/packages/InterfaceDB.Authentication/1.0.0-preview.23) | 68,644 | `547fd420f096268f01d5dc11240202f129d6eb2dfcdb8cd27806920151dc347d` |
| [InterfaceDB.ConflictResolution](https://www.nuget.org/packages/InterfaceDB.ConflictResolution/1.0.0-preview.23) | 30,826 | `b60e8c09189e7c66c83d003e2c9f0d5a2cbb9d035c1cd9e41d3c3985ce7b6205` |
| [InterfaceDB.Core](https://www.nuget.org/packages/InterfaceDB.Core/1.0.0-preview.23) | 36,145 | `93a71bc7e5676d7b8923a2a2e30fbb013dd51110df13b95269aa170c82a2e0ed` |
| [InterfaceDB.Core.Abstractions](https://www.nuget.org/packages/InterfaceDB.Core.Abstractions/1.0.0-preview.23) | 21,062 | `28b123aa012848fd204116fa8b62674fa24c9c630b769c93cadfbcd16bf86859` |
| [InterfaceDB.Networking](https://www.nuget.org/packages/InterfaceDB.Networking/1.0.0-preview.23) | 53,038 | `cae812cf9704e6e6f5398e29f9314c65dc582050189a0e310c33403abf62932f` |
| [InterfaceDB.Networking.DynamicServers](https://www.nuget.org/packages/InterfaceDB.Networking.DynamicServers/1.0.0-preview.23) | 64,390 | `5451e45c50d0563200a2da7c447b224c49af17e99dcfcd8f79dd11b438918832` |
| [InterfaceDB.Networking.P2P](https://www.nuget.org/packages/InterfaceDB.Networking.P2P/1.0.0-preview.23) | 56,025 | `0ccbba8728e6fb647849b2a857b136ab5a52c3cf05e630f30e7c90bd9a11010a` |
| [InterfaceDB.Repositories](https://www.nuget.org/packages/InterfaceDB.Repositories/1.0.0-preview.23) | 228,707 | `ec4f1211356a44513052f3f943b646a17594d1e641b25a2eecc37f53667d03b7` |
| [InterfaceDB.Serialization.Protobuf](https://www.nuget.org/packages/InterfaceDB.Serialization.Protobuf/1.0.0-preview.23) | 31,947 | `63a8e134ea5317495289c9b64576d81d4dadb0c5467b589ceeaeb5316bbb6e1e` |
| [InterfaceDB.Storage.Abstractions](https://www.nuget.org/packages/InterfaceDB.Storage.Abstractions/1.0.0-preview.23) | 22,051 | `ba303fa473cf99c9256ac92269c59ba9671852549ee9a481199d4b019799e969` |
| [InterfaceDB.Storage.Atlas](https://www.nuget.org/packages/InterfaceDB.Storage.Atlas/1.0.0-preview.23) | 208,746 | `c5049319c57f9cd0ccc6bda707c4a2d3858e5469b938881e9013519287789431` |
| [InterfaceDB.Storage.File](https://www.nuget.org/packages/InterfaceDB.Storage.File/1.0.0-preview.23) | 44,802 | `0deec603b76697050c02dbdd34c3cd7d9dc747634f4a10dca2db2ad2af2fb0c3` |
| [InterfaceDB.Storage.Memory](https://www.nuget.org/packages/InterfaceDB.Storage.Memory/1.0.0-preview.23) | 23,042 | `1857e58639adde5c4ebb4f4a23e65d1a64ebbc17cb897344d5fb9306351fdfdb` |
| [InterfaceDB.Storage.SegmentCore](https://www.nuget.org/packages/InterfaceDB.Storage.SegmentCore/1.0.0-preview.23) | 254,214 | `41c6a6f89c59abb41c2b85b8b338a34003ab9dbad1026a489604d7e55a2137bd` |
| [InterfaceDB.Transport](https://www.nuget.org/packages/InterfaceDB.Transport/1.0.0-preview.23) | 296,792 | `71e1ec8c511132ea2fc2d1895ca7698906a80a5dd8455585f95a5a6c357e7d98` |
| [InterfaceDB.Transport.Atlas](https://www.nuget.org/packages/InterfaceDB.Transport.Atlas/1.0.0-preview.23) | 21,458 | `7485e1707006a55b91fa27526bf76112438e3e6fdd73c4a70204b9861fa2f686` |
| [InterfaceDB.Transport.Repositories](https://www.nuget.org/packages/InterfaceDB.Transport.Repositories/1.0.0-preview.23) | 112,031 | `609e9653159c82af508b7f13059c9756c4808714485e7f7de9a31298e2503584` |
