# Preview.21 validation and publication

NuGet.org published all 18 MIT packages for `1.0.0-preview.21` on 21 December 2026
between 08:24:35.797 and 08:24:42.043 UTC.
The [runtime tag](https://github.com/ToolMaker/InterfaceDB/tree/v1.0.0-preview.21)
and the signed packages identify
[`bbf8b1d0c0555e9a2eb8cf4424e3f5da900ce509`](https://github.com/ToolMaker/InterfaceDB/commit/bbf8b1d0c0555e9a2eb8cf4424e3f5da900ce509).

[Read the upgrade guide](preview21-release-notes.md) before updating.
The packages target managed .NET 10. We plan to move engine development to Rust.
Long-term support for this C# repository remains undecided. No retirement date has been set.

## Release checks

[Windows and Linux CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/50755122365)
preceded [the publication run](https://github.com/ToolMaker/InterfaceDB/actions/runs/50758859536).
Each row represents a separate run. The package consumers ran 13 projects including
the Studio tests, using the tagged Studio source with package references. The 14-project
source runs also include analyzers. Repeated checks across environments share test cases.

| Environment | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| [Windows CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/50755122365/job/156620796111) | 2,348 | 0 | 11 |
| [Linux CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/50755122365/job/156620796506) | 2,352 | 0 | 7 |
| [Linux publication](https://github.com/ToolMaker/InterfaceDB/actions/runs/50758859536/job/156632969008) | 2,352 | 0 | 7 |
| Windows source, first local run | 2,343 | 1 | 15 |
| Windows, candidate packages | 2,313 | 0 | 15 |
| Windows, signed packages from NuGet.org | 2,313 | 0 | 15 |

Both CI jobs discovered 2,359 cases. The two skip lists had no tests in common.
Windows CI ran four link-related tests that were skipped on the local machine.
The local source run had one [backup failure](#windows-backup-observation).
All 2,328 test outcomes matched between the two package runs. Both also passed all 50
integration checks.

We restored the solution with dependency auditing and built it in Release with .NET SDK
10.0.403 on Windows. A second build attempted to copy files while the test host held them
open. That build failed. After the tests finished, the rebuild passed with zero warnings
and zero errors.

## Upgrades and compatibility

The following checks ran on Windows with a separate consumer compiled against
[preview.20](preview20-validation.md) and consumers built against the local candidate
and the published preview.21 packages.

- File, SegmentCore and Atlas each reopened encrypted records with both MessagePack
  and Protobuf. We tested reads and updates in both directions. Each direction used
  six stores with 10 records each, two concrete types, envelope encryption and an
  encrypted field. One build created the data, the other updated it, and the
  original reopened it. Values and saved revisions
  matched, unsaved edits stayed private, stale saves failed and subscription counts
  matched the successful writes. The checks used unchanged keys and policies.
- The 11 existing sample-host tests passed with a preview.20 client and preview.21
  host, then again with the versions reversed. They cover the original protocol,
  certificate login, native accounts, restart, contract descriptions and configuration
  errors. [TCP record access](tcp-record-access.md) requires both ends to opt in.
- Minimal applications using only the selected package and Microsoft DI verified
  File and Memory isolation, each log provider independently, and separate registration
  of the P2P and dynamic server managers. The dependency graphs excluded unrelated
  providers and network managers.
- The SDK compared all ten existing package APIs with preview.20. We used each
  build’s own dependencies to resolve SegmentCore and `Microsoft.NET.StringTools`.
  The comparison found no breaking changes to the public APIs.
- A precompiled preview.20 consumer also updated the 60 encrypted records using
  preview.21 assemblies with a new dependency manifest. A precompiled relationship
  sample kept the invoice and revision intact through a linked customer change and deletion.

The SegmentCore upgrade tool reopened and restored stores from preview.2, preview.20 and preview.21.
Each retained two entries and checkpoint generation 3. The strict conversion demo verified
one encrypted record per durable provider. The SegmentCore pilot verified 2,100 restored
records. The materialization self-test and both repository benchmark smoke checks exercised
correctness. No new performance claims follow from these runs.

## Windows backup observation

During the first local Windows source run, `RestoreBackup_RejectsUnsupportedRouterBeforePublishingDestination`
received “Access is denied” when publishing its **backup** directory, before the test
changed the router or attempted restore. The Windows directory rename implementation
matches preview.20 apart from namespace changes. The test then passed 15 consecutive
isolated runs and all three full SegmentCore repeats (247 passed and two platform skips per run).
The cause remains unconfirmed. This failure occurred in a different path from the
[Windows record replacement fix](engine-modules-validation.md#corrections-found-during-validation).

An additional Windows probe ran 60 cycles each on the published preview.20 packages,
the local preview.21 candidate and the signed preview.21 packages. All 180 cycles created
a backup, rejected an unsupported router without publishing a restore directory, then
restored the original manifest and checked the saved payload. The probe does not explain
the initial denial or establish a failure rate on other machines.

## Package integrity

- The NuGet catalog listed all 18 packages under the runtime commit. Each download
  matched its listed size and SHA-512. NuGet repository signature verification passed
  for all 18. The ten signed preview.20 baselines also matched their previously
  recorded SHA-256 values.
- All 18 public gallery pages showed the correct version, ToolMaker as owner, the
  Rust direction and support notice, and the tagged upgrade link. Archive checks
  verified MIT licensing, the expected assembly, README, release notes, dependencies
  and allowed contents, including the Protobuf schema.
- A fresh cache restored the exact versions from NuGet.org alone. All restored package
  files matched the downloads. The [relationship example](../samples/InterfaceDB.Relationships)
  also passed against the signed packages.
- The published Linux build and local Windows build differed in DLL file hashes. Across
  all 18 assemblies, the comparison matched 19,207 method signatures and 18,429
  managed method bodies, including exception regions. The ten existing assembly
  identities also matched preview.20.

## Qualification limits

The checks used synthetic data. Live Keycloak and Docker deployments, mobile-device execution
and actual power loss were outside this release run. See the
[remaining qualification work](roadmaps.md#remaining-work).

## Public package hashes

SHA-256 values cover the signed NuGet.org archives.

| Package | SHA-256 |
| --- | --- |
| [InterfaceDB](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.21) | `8AAE3C0B3056C7D044C60828C4C8FDF068805A5A36B54489D7B1F8334AF51BFC` |
| [InterfaceDB.Storage.SegmentCore](https://www.nuget.org/packages/InterfaceDB.Storage.SegmentCore/1.0.0-preview.21) | `72916C6FC9BC7BD76082E78898A58EFF84EF5F84E7FD3A8053925EBA623A0A03` |
| [InterfaceDB.Authentication](https://www.nuget.org/packages/InterfaceDB.Authentication/1.0.0-preview.21) | `86C59D4179B80322D9D0AE1D55EFA41A5A9AEA793BBCA62FFEF47F69737D64BF` |
| [InterfaceDB.Transport](https://www.nuget.org/packages/InterfaceDB.Transport/1.0.0-preview.21) | `F896570DCF0327FAC83D4E2D9E380E479010161F2B05EFF8A61EE351D75C6E30` |
| [InterfaceDB.Repositories](https://www.nuget.org/packages/InterfaceDB.Repositories/1.0.0-preview.21) | `402BD3002009B25CFC01CB2C53933C9AC7224406662211023E244024E6DECA67` |
| [InterfaceDB.ConflictResolution](https://www.nuget.org/packages/InterfaceDB.ConflictResolution/1.0.0-preview.21) | `DB6CC05CED642AE4C0FC6A712FB0730D168FF33FD3FE2587C8DC81B49AD46A9E` |
| [InterfaceDB.Transport.Repositories](https://www.nuget.org/packages/InterfaceDB.Transport.Repositories/1.0.0-preview.21) | `B44696D2698EE38B10D480CC593BA238A9F69214BC8A1FB95644ACAAE9F38461` |
| [InterfaceDB.Transport.Atlas](https://www.nuget.org/packages/InterfaceDB.Transport.Atlas/1.0.0-preview.21) | `8ADF85855DF10A55B297ADD5E42EAF5492B1D7FB27FEE59E54AB2EB0B2DA1BC9` |
| [InterfaceDB.Storage.Atlas](https://www.nuget.org/packages/InterfaceDB.Storage.Atlas/1.0.0-preview.21) | `3E3A06AFF2CE318DF8C3D55D24714190789135CD910BCDD43CDC0B55A776F274` |
| [InterfaceDB.Serialization.Protobuf](https://www.nuget.org/packages/InterfaceDB.Serialization.Protobuf/1.0.0-preview.21) | `7B3E561450A7C6D6178F5C53AC0DCF68695D8E46CA6C8199E60C9F16A1736D94` |
| [InterfaceDB.Networking](https://www.nuget.org/packages/InterfaceDB.Networking/1.0.0-preview.21) | `620D55E556BC340ED9D89932558747FF2296831BB56A413ACD41C0DC9C890ABB` |
| [InterfaceDB.Networking.P2P](https://www.nuget.org/packages/InterfaceDB.Networking.P2P/1.0.0-preview.21) | `41DCA7BC2672DFE0918C3C4D255EF7B7959A885A68951057A1A408787FD901A2` |
| [InterfaceDB.Networking.DynamicServers](https://www.nuget.org/packages/InterfaceDB.Networking.DynamicServers/1.0.0-preview.21) | `DDF821275811757BFC60FD9E603C48371548ADDE1F723F1633689C7231099D23` |
| [InterfaceDB.Core.Abstractions](https://www.nuget.org/packages/InterfaceDB.Core.Abstractions/1.0.0-preview.21) | `C9759D82D1E4EDB637774D2CEE70B045DA5E80CCB05DD1D1FAAC6240753E1FAF` |
| [InterfaceDB.Core](https://www.nuget.org/packages/InterfaceDB.Core/1.0.0-preview.21) | `45BC3D942F1450321D5B6DC02A9AD6234AA9EAD03F1D3C74D78D86156F81C908` |
| [InterfaceDB.Storage.Abstractions](https://www.nuget.org/packages/InterfaceDB.Storage.Abstractions/1.0.0-preview.21) | `B898DA1A5E437B79C178570DB055A241C9221622BB4516286228E5285CB923DD` |
| [InterfaceDB.Storage.File](https://www.nuget.org/packages/InterfaceDB.Storage.File/1.0.0-preview.21) | `1F79BAC3549C75DD4641724E00C33BCF2DD5781496234A658FAEF1639235DCAB` |
| [InterfaceDB.Storage.Memory](https://www.nuget.org/packages/InterfaceDB.Storage.Memory/1.0.0-preview.21) | `E879318AEFC35F5969D73BE2D2D42FE8D82B116752C7224E4B7AAED2FF336144` |
