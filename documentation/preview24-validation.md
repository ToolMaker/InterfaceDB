# InterfaceDB 1.0.0-preview.24 release verification

[Upgrade notes](preview24-release-notes.md) · [Storage requirements](current-runtime.md) · [Package list](../Scripts/PackageProjects.json) · [NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.24)

**All 18 packages are live on NuGet.org.** Verification completed on 27 December 2026 UTC.
Each archive identifies
[bc30795f880f67746ed5eb0e1091f2d0b3649540](https://github.com/ToolMaker/InterfaceDB/commit/bc30795f880f67746ed5eb0e1091f2d0b3649540),
the commit marked [v1.0.0-preview.24](https://github.com/ToolMaker/InterfaceDB/tree/v1.0.0-preview.24).
The package IDs match preview.23. All 18 packages target .NET 10 and use the MIT
license. Storage options include Memory, File, SegmentCore and Atlas. The Studio
viewer remains available from source.

**Plan a coordinated upgrade.** The default SegmentCore layout created by preview.20 or
preview.23 does not open in this build, including as a TCP host's backing store.
All TCP peers must support IDBT 4. Typed leases require `idb-lease/7`.
Keep a complete, verified backup and test the deployment separately before switching.
Read the [cutover procedure](current-runtime.md#before-switching) first.

## Verification runs

[Windows and Linux CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/52104153202)
passed before tagging. The [publication workflow](https://github.com/ToolMaker/InterfaceDB/actions/runs/52107664622) ran the Docker and Keycloak
checks, standard suites, integration and smoke tests, built the archives and tested a
clean consumer before publishing. Each row represents a separate run. The same tests
appear in several runs. Do not add these totals together.

Local source checks started at [009ed09](https://github.com/ToolMaker/InterfaceDB/commit/009ed09c85acfadfbdc915161ea5a92fc8c156e4).
Only the documentation and package release notes changed before the tag. Both
hosted CI platforms and the package checks below used the final revision.

| Scope | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Windows source, local | 2,879 | 0 | 15 |
| Linux source, local container | 2,883 | 0 | 11 |
| Docker and Keycloak, local | 19 | 0 | 0 |
| GitHub Windows CI | 2,883 | 0 | 11 |
| GitHub Linux CI | 2,883 | 0 | 11 |
| Tagged Docker and Keycloak suites | 19 | 0 | 0 |
| Tagged Linux release suites | 2,883 | 0 | 11 |
| Local packages on Windows | 2,848 | 0 | 15 |
| Signed packages on Windows | 2,848 | 0 | 15 |
| Windows skips on Linux, local packages | 15 | 0 | 0 |
| Windows skips on Linux, signed packages | 15 | 0 | 0 |

The 14 standard test projects include the analyzer suite. The package runs
use the 13 runtime test projects with package references. For those projects,
every Windows result matched across the source build, local packages and signed
downloads. **All 2,863 signed-package cases passed across the two platforms.**
The 2,848 Windows passes and the 15 Windows skips rerun on Linux account for
that total.

Every case skipped in one local source run passed on the other platform. Four
link tests skipped on the local Windows machine also ran on the hosted Windows
runner. The extra Linux package runs used a non-root account. The three container
suites used isolated Keycloak and Docker hosts.

- The release solution and the standalone repository smoke runner built on Windows
  without warnings or errors. Direct and transitive package checks completed. Integration
  runs covered 50 checks, with the materialization test and SegmentCore production
  pilot checked separately. The two repository smoke configurations used 200 and 32 records.
- Verified the public source boundary, package versions, expected libraries, MIT
  licenses, dependencies and package readmes. Downloaded all signed archives and
  checked their signatures, repository commits and hashes. A strict .NET API comparison
  of the signed packages against the local build passed for all 18.
- The comparison against preview.23 reported 54 compatibility diagnostics across seven
  packages. This count includes accessors. The [application changes](current-runtime.md#application-changes)
  list removed and replaced entry points. Recompile custom extensions and consumers.
- Ran all nine [guide examples](examples) twice with the signed packages, including
  checks that saved data could be reopened. Checked the local provider registration
  through dependency injection. Also restored an application from a local mirror
  of the 18 signed packages into a fresh cache and verified all 18 archive hashes.

## Upgrade checks

| Test | Outcome |
| --- | --- |
| New File, SegmentCore and Atlas databases | All nine plain, encrypted MessagePack and encrypted Protobuf fixtures opened, updated and reopened. |
| Existing File and Atlas from preview.20 and preview.23 | All six fixtures per release opened, accepted an update and reopened successfully. |
| Existing default SegmentCore from both earlier releases | All three formats per release were refused, as were both default TCP backing stores. The refused opens left the test files unchanged. |
| Nondefault SegmentCore | Four engine and stripe combinations were exercised per earlier release. Only engine 1.1 with v2 stripe metadata opened. [Details](current-runtime.md#segmentcore-upgrade-checks). |
| TCP client and host versions | Loopback tests covered all nine client and host pairings. A raw ping and an authenticated typed save and read worked between preview.24 peers. All four combinations with one preview.24 peer and one preview.20 or preview.23 peer failed. |

The repository tests used synthetic records. They covered Unicode and indexed queries,
revision checks, unsaved edits, notifications, encrypted fields, nulls and stale writes.
These checks apply to the tested configurations. They do not qualify arbitrary
application data, a physical power failure, a mobile device or sustained load.
Earlier performance reports apply to the configurations and revisions they measured.

## Signed archive hashes

Hashes cover the original NuGet.org files after signing. A local unsigned package
with the same code has a different archive hash.

| Package | SHA-256 |
| --- | --- |
| [InterfaceDB](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.24) | `0e0b9fc8151a6e44f541f379c2bdbe446a1507c4b2bc72ac33fb0bd2b8d3ffb1` |
| [InterfaceDB.Authentication](https://www.nuget.org/packages/InterfaceDB.Authentication/1.0.0-preview.24) | `b416a2977947adae085d875128e3e0103047f372d4f6bddfb398566ad88ea191` |
| [InterfaceDB.ConflictResolution](https://www.nuget.org/packages/InterfaceDB.ConflictResolution/1.0.0-preview.24) | `4555c5cb70fc50dfa0964a6f06be411c742ee8ea3b52727477d592619606039c` |
| [InterfaceDB.Core](https://www.nuget.org/packages/InterfaceDB.Core/1.0.0-preview.24) | `1c212182722374ee0ef7c781478a73d0a7c800cef622b285852b89cb350c6124` |
| [InterfaceDB.Core.Abstractions](https://www.nuget.org/packages/InterfaceDB.Core.Abstractions/1.0.0-preview.24) | `2ad46dcf0adfdcd73393970b4b94390a66dd200fdd493509cb303bb016f34a9f` |
| [InterfaceDB.Networking](https://www.nuget.org/packages/InterfaceDB.Networking/1.0.0-preview.24) | `41a0b8fa1873ae10fe569d49fbe4d214336c3d53275efcb02f2ace9de1dee8be` |
| [InterfaceDB.Networking.DynamicServers](https://www.nuget.org/packages/InterfaceDB.Networking.DynamicServers/1.0.0-preview.24) | `07284cd56e2a47ae87edb71712f8d1206f6b8386e033dbd1c4c08ba318c2705b` |
| [InterfaceDB.Networking.P2P](https://www.nuget.org/packages/InterfaceDB.Networking.P2P/1.0.0-preview.24) | `487a22966371035e7b534e6dcd860d67b91d751a76af84ecaaf9549bd68d31f6` |
| [InterfaceDB.Repositories](https://www.nuget.org/packages/InterfaceDB.Repositories/1.0.0-preview.24) | `c3f99a4a57ca5f002aaa71b0ed33d96f0a249bc4e8a49ca282b3ed2fd5b56c24` |
| [InterfaceDB.Serialization.Protobuf](https://www.nuget.org/packages/InterfaceDB.Serialization.Protobuf/1.0.0-preview.24) | `d24779c7152657714b3d4a761eb391189af0cc3ccf7561c6c0d0483d5d0e5cc0` |
| [InterfaceDB.Storage.Abstractions](https://www.nuget.org/packages/InterfaceDB.Storage.Abstractions/1.0.0-preview.24) | `86d7109fa0e092b87a582697f7a1f0c4b1bfb2b0d1e263d19f9646bca59c7f0f` |
| [InterfaceDB.Storage.Atlas](https://www.nuget.org/packages/InterfaceDB.Storage.Atlas/1.0.0-preview.24) | `fb93788d3e2122db36a4ef4cd07f1b88f841684057b3ea2532ecf9cd3a26f99c` |
| [InterfaceDB.Storage.File](https://www.nuget.org/packages/InterfaceDB.Storage.File/1.0.0-preview.24) | `432769099b5b2099ab8147281804ef8c2cb1d73e1bf603e62adb9a0094d2a263` |
| [InterfaceDB.Storage.Memory](https://www.nuget.org/packages/InterfaceDB.Storage.Memory/1.0.0-preview.24) | `6eb8f3c46f380df880097aef2095ff7b9ca2ecb84a85ab3ebbadd3224730a7b2` |
| [InterfaceDB.Storage.SegmentCore](https://www.nuget.org/packages/InterfaceDB.Storage.SegmentCore/1.0.0-preview.24) | `61002e4a63d037e3827cdae4d79b4cdaad8e2f5cd4af365392ba91406074f53c` |
| [InterfaceDB.Transport](https://www.nuget.org/packages/InterfaceDB.Transport/1.0.0-preview.24) | `8ec6f9335aefe148884d831a33c6adc0567e147fd60c15c8acea6cd25ae3aa6e` |
| [InterfaceDB.Transport.Atlas](https://www.nuget.org/packages/InterfaceDB.Transport.Atlas/1.0.0-preview.24) | `109284e3b674f364467cbcd68781834ec585c96b1b0e2824e76601997c4a3143` |
| [InterfaceDB.Transport.Repositories](https://www.nuget.org/packages/InterfaceDB.Transport.Repositories/1.0.0-preview.24) | `0c3e55c37d467d3da3b23019baba5e7c21926412f806a8739879334c3c7ba19a` |
