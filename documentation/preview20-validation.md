# Preview.20 validation and publication

NuGet.org published all ten MIT packages for `1.0.0-preview.20` on 14 December 2026
between 16:51:35.327 and 16:51:37.343 UTC. The [runtime tag](https://github.com/ToolMaker/InterfaceDB/tree/v1.0.0-preview.20)
and the signed archives identify commit
[`37045a74b3081b998bdf646e07e32f2fc8411211`](https://github.com/ToolMaker/InterfaceDB/commit/37045a74b3081b998bdf646e07e32f2fc8411211).
Use the [upgrade guide](preview20-release-notes.md) before enabling repository access
declarations or per-dataset keys. Installing the packages alone leaves existing encryption
settings and stored data in place.

The [Windows File peer-write issue](#windows-file-peer-writes) remains open.

## Release checks

[Windows and Linux CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/49334531396)
completed before the [publishing workflow](https://github.com/ToolMaker/InterfaceDB/actions/runs/49339079195).
Each row is a separate run. The package runs exercise all ten runtime suites.
The source builds also include the analyzer suite.

| Run | Suites | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: | ---: |
| [Windows CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/49334531396/job/151812558564) | 11 | 2,086 | 0 | 11 |
| [Linux CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/49334531396/job/151812557677) | 11 | 2,092 | 0 | 5 |
| [Linux publication](https://github.com/ToolMaker/InterfaceDB/actions/runs/49339079195/job/151828948383) | 11 | 2,092 | 0 | 5 |
| Windows, locally packed libraries | 10 | 2,051 | 0 | 15 |
| Windows, signed libraries from NuGet.org | 10 | 2,051 | 0 | 15 |

Platform skips cover filesystem permissions, case sensitivity, links, Windows file
sharing and retry behavior. The Windows and Linux CI skip lists have no overlap.
All 2,066 runtime test outcomes matched between the two consumer runs,
including 50 key-related cases and 30 access and cache cases that passed
in each run.

The Windows Release build reported two CS0618 warnings in
tests of the obsolete revision generator. The solution audit of 38 projects and
the isolated restores found no known direct or transitive dependency advisories
at the time of verification.

The integration harness passed all 50 checks on both package builds using its
executable. An extra candidate invocation via `dotnet InterfaceDb.IntegrationTests.dll`
ran 47 checks successfully and timed out on three child-process tests.
The [harness](../InterfaceDb.IntegrationTests/Program.cs) starts children with
`Environment.ProcessPath`, which pointed to `dotnet` in that invocation.
Use the executable or the [documented command](releasing.md#validate-and-pack)
so children start the harness. All three then passed without code changes.

The strict legacy conversion demo reopened encrypted records on File, SegmentCore
and Atlas. The SegmentCore upgrade check and quick production pilot, the object
materialization checks and both repository benchmark smoke tests passed. These
runs checked correctness.

## Upgrading from preview.19

The upgrade checks used separate test stores written with the
[verified preview.19 packages](preview19-validation.md). The checks ran once against the
candidate and again against the signed preview.20 packages.

| Scenario | What the check verified |
| --- | --- |
| Existing encryption settings | With the existing access policy and no key migration, the original keys reopened 192 local records and 32 TCP records twice. Both passes checked values and revisions. |
| Local key migration | 192 records across File, SegmentCore and Atlas with MessagePack and Protobuf. Indexed reads returned the original values and revisions. |
| JWT over TLS | Two accounts used the same storage keys. All 32 records retained their account-specific values and revisions. A separate paged run verified 548 records across the two accounts and serializers. |
| Resuming key migration | Ten process exits between commits. Six local stores resumed with seven records already converted and 25 remaining. Four TCP partitions resumed with three converted and five remaining. A second pass using only the new keys rewrote zero records. |
| Linked repositories | All nine ordered provider pairs with the serializers swapped between sides, for 18 cases. An updated customer changed the join results while the original invoice and its revision survived another reopen. |
| TCP compatibility | Eleven sample-host tests in each direction between preview.19 and preview.20. Cases included certificate login, discovery, native password login, restart and configuration rejection. |

The mixed-version tests used existing access settings. Upgrade the host before
enabling [typed repository access](repository-access.md). Coordinate readers and
writers before [key migration](scoped-encryption.md#upgrade-an-existing-store).
Older clients cannot decrypt the new scoped ciphertext.

## Package integrity

- The SDK compared the ten candidate packages against the verified preview.19
  baseline and reported no breaking public API changes. Assembly names and
  versions stayed the same.
- Isolated consumers used exact versions, fresh caches and no runtime project
  references. The final restore used NuGet.org alone. All ten restored archives
  matched the independently downloaded copies. In a separate .NET 10 class
  library, both installation commands from the upgrade guide succeeded and
  the user-scoped contract example built with warnings treated as errors.
- Each archive passed NuGet repository signature verification and matched the
  catalog SHA-512, size, commit, MIT license, README, assembly and dependency
  inventory checks. The packaged Protobuf schema matched the source. The ten
  gallery pages identified ToolMaker as owner and linked the tagged upgrade guide.
- The Windows and Linux DLL file hashes differed. The comparison matched all
  16,308 method signatures and all 15,730 managed method bodies, including
  exception regions, between the Windows candidate and the Linux-built signed
  packages. Each build ran separately.

## Windows File peer writes

The [preview.19 finding](preview19-validation.md#known-windows-file-issue-during-peer-updates)
also applies to preview.20. All three peer resume modes passed in the standard
suites. A separate Windows test held a reader open through the replacement.

1. Save a record in a durable File peer, wait for publication and read it back.
2. Keep the local record open with read access and `FileShare.ReadWrite | FileShare.Delete`.
   Edit the record and save it through the peer repository while that reader is open.
3. Close the reader. Confirm the faulted repository requires a reopen. Reopen the
   same store and journal, verify the edited value and count, and wait for the
   synchronization queue to drain.

The first candidate probe reported three `IOException` failures. The recovery run
checked for Win32 error 5 in the inner exception. On each build, the control save
without a reader succeeded and all three saves with a reader returned access denied.
Every recovery run retained the edit, contained exactly one record and drained
the queue. The reader responsible for intermittent failures in ordinary use
is still unknown. Forced overlaps do not estimate production frequency.

Treat the write outcome as uncertain. Keep the journal and store together, reopen
with the same account and dataset, and verify the edit before retrying. This recovery
check applies to the journaled peer repository. Standalone File writes have
different recovery behavior.

## Further qualification

Live Docker and Keycloak acceptance, mobile device checks and physical power cuts
were outside this run. Process interruption covers a narrower failure than loss
of power during a disk write. See the [stable release requirements](roadmaps.md#remaining-work).

## Public package hashes

SHA-256 values cover the signed NuGet.org archives.

| Package | SHA-256 |
| --- | --- |
| [InterfaceDB](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.20) | `86BF081CAE24B22B0C67574C87D63769735048F78C8F08A5803D6B357782E78B` |
| [InterfaceDB.Storage.SegmentCore](https://www.nuget.org/packages/InterfaceDB.Storage.SegmentCore/1.0.0-preview.20) | `F2F354E49EB76CC261585D84404F055DEFB0CF20A8ED2179D06B313983F2E16B` |
| [InterfaceDB.Authentication](https://www.nuget.org/packages/InterfaceDB.Authentication/1.0.0-preview.20) | `0FDFDD118D499EE9EF6A92CB01980946ACA6863597E9D1085AD82F95BC34DA79` |
| [InterfaceDB.Transport](https://www.nuget.org/packages/InterfaceDB.Transport/1.0.0-preview.20) | `AB58F05CD2431850EF65824155849D85708F4076BDB70E4D3777508D6D80FB79` |
| [InterfaceDB.Repositories](https://www.nuget.org/packages/InterfaceDB.Repositories/1.0.0-preview.20) | `634BACEAE58076F98DAE3C3B1FE3EF1D50DE30BD897D9E9AB124352E64E97EE1` |
| [InterfaceDB.ConflictResolution](https://www.nuget.org/packages/InterfaceDB.ConflictResolution/1.0.0-preview.20) | `E0D57C0BD6B842739BF2DC2FA96BD6D77C36A37BCEE95FB049BF45496A0C20E6` |
| [InterfaceDB.Transport.Repositories](https://www.nuget.org/packages/InterfaceDB.Transport.Repositories/1.0.0-preview.20) | `68518DBDFD2926B869B726E84A297799D1D0B75A3FB1DE57D89316F01C60779F` |
| [InterfaceDB.Transport.Atlas](https://www.nuget.org/packages/InterfaceDB.Transport.Atlas/1.0.0-preview.20) | `579F45C418E16AF33319C8A2CD239E9C0C6FEF726CBCFD72981452E75D6D50F8` |
| [InterfaceDB.Storage.Atlas](https://www.nuget.org/packages/InterfaceDB.Storage.Atlas/1.0.0-preview.20) | `DCDE42C2154A9DF5CD66FEDA49F7F969080846C44D173FDAE70DF5829865D7F4` |
| [InterfaceDB.Serialization.Protobuf](https://www.nuget.org/packages/InterfaceDB.Serialization.Protobuf/1.0.0-preview.20) | `CC07D1607B14FA385F41051C289FF9EEBA7A5661C08F49B270E861DDB7EA9BBA` |
