# Preview.19 validation and publication

NuGet.org published all ten `1.0.0-preview.19` packages between
00:40:05 and 00:40:07 UTC on 14 December 2026.
The [runtime tag](https://github.com/ToolMaker/InterfaceDB/tree/v1.0.0-preview.19)
and each package point to commit
[`63886a911c67e828d99a98bfa9391acb8cd8a1ae`](https://github.com/ToolMaker/InterfaceDB/commit/63886a911c67e828d99a98bfa9391acb8cd8a1ae).
See the [upgrade guide](preview19-release-notes.md) and [linked reads](relationships.md).

## Release checks

[Windows and Linux CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/49184291090)
completed before the [publish job](https://github.com/ToolMaker/InterfaceDB/actions/runs/49186014050).
The pre-publication checks passed. The first run against the signed packages found
[one intermittent Windows File issue](#known-windows-file-issue-during-peer-updates).
The table preserves that result and reports the affected suite rerun separately.

| Run | Suites | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: | ---: |
| Local Windows build | 11 | 1,921 | 0 | 13 |
| [Windows CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/49184291090/job/151304203860) | 11 | 1,924 | 0 | 10 |
| [Linux CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/49184291090/job/151304203556) | 11 | 1,930 | 0 | 4 |
| [Linux publishing workflow](https://github.com/ToolMaker/InterfaceDB/actions/runs/49186014050/job/151309724723) | 11 | 1,930 | 0 | 4 |
| Local NuGet package consumers | 10 | 1,890 | 0 | 13 |
| NuGet.org package consumers, initial run | 10 | 1,889 | 1 | 13 |
| Managed transport suite rerun, NuGet.org | 1 | 369 | 0 | 0 |

The Windows and Linux suites have different platform requirements for permissions,
case-sensitive paths, file sharing and links. The local Windows run passed the four
cases skipped on Linux. Linux passed the cases skipped on Windows. The package
consumer runs covered all ten runtime suites without filters. The initial signed-package run
matched 1,902 of the 1,903 local runtime test outcomes, including the skips.
Analyzer tests ran in the solution builds.
The local Release build reported two CS0618 warnings in tests of a legacy revision generator.

The integration harness passed all 50 checks. The materialization checks, SegmentCore
quick pilot, repository smoke matrix and storage review smoke test also passed.
The source solution and both isolated package restores reported no known dependency
advisories during verification. Consumers of InterfaceDB.Authentication resolved
Microsoft.Bcl.Cryptography 10.0.16.

## Known Windows File issue during peer updates

On Windows, a peer save can throw `IOException` with Win32 error 5 while replacing
an existing local File record. The initial NuGet.org run encountered this in
`Peer_FromNowReconnectUsesIndependentResumeMode` with `ResumeRange`, on
[the save of an edited record](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.19/tests/InterfaceDB.Transport.Repositories.Tests/PeerHistoryTests.cs#L96)
before the disconnected peer resumed. The resume assertions had not run yet.

- Repeating the three test cases 12 times gave four failures in 36 cases on
  preview.19 and four in 36 with the previous preview.18 packages. Those counts
  demonstrate recurrence on this machine. They do not estimate production rates.
- In a separate test using the published preview.19 packages, a reader holding
  the destination open with read, write and delete sharing reproduced the Windows
  error in three of three attempts. The reader in the original failure is unknown.
- In 48 more recovery trials with no forced overlap, two writes returned this
  error. In both cases and in all three forced failures the affected repository
  required reopening. With the original journal and store, the edit was present,
  the three expected records were available and pending synchronization drained.

**Operational guidance.** Treat the failed save as uncertain. Stop using that peer
repository and reopen it with the same store, journal, account and dataset. Verify
the record before deciding whether to retry. Preserve the journal. These results
apply to the tested peer path, which journals before writing the local copy.
They provide no general recovery guarantee for standalone File writes. The issue
remains open in preview.19. See [peer recovery](peer-replicated-repository.md#write-and-startup-behavior).

## Upgrade and package checks

- The .NET SDK's API compatibility check compared each package against the
  [verified preview.18 archive](preview18-validation.md) and reported no breaking API
  changes. Review the claim restrictions and serializer limits in the upgrade guide.
- A separate application wrote orders and customers with preview.18. The upgrade
  check covered all nine ordered pairings of File, SegmentCore and Atlas with
  MessagePack and Protobuf swapped between the two sides, for 18 cases per build.
  The checks covered automatic linking on first read, ordinary reads after
  `InitializeAsync()`, stable keys and revisions, customer updates, unchanged orders
  and another reopen. Both the candidate and the packages from NuGet.org passed.
- Six loopback TCP cases per build paired a preview.18 client with a preview.19
  sample host and a preview.19 client with a preview.18 host. Both directions passed
  certificate login with contract discovery on and off, persistence, and native
  password login across a host restart. Both sides used the patched cryptography
  library. These checks cover the tested combinations only.
- Each consumer restore used a fresh package cache with exact versions and no runtime
  project references. The final restore used NuGet.org alone. The cached packages
  matched the independently downloaded archives.
- For each public archive, verification covered the NuGet.org repository signature,
  ToolMaker ownership, NuGet catalog SHA-512 and size, source commit, MIT license,
  release notes, README, assembly and dependency inventory. The optional Protobuf
  schema matched the source. All ten package pages showed preview.19 and linked to
  the upgrade guide.
- Assembly hashes differed between the local Windows build and the hosted Linux
  build. The assembly names and versions matched. All 14,998 managed method
  bodies and their corresponding signature blobs matched byte for byte.
  Both builds were tested independently.

Live Docker and Keycloak acceptance, mobile device testing and physical power-loss
testing were outside this run. The [stable release criteria](roadmaps.md#stable-10-release-gate)
still apply.

## Public package hashes

SHA-256 values cover the signed archives from NuGet.org.

| Package | SHA-256 |
| --- | --- |
| [InterfaceDB](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.19) | `4E4809ECC08C321BA7A453B0CF0A18D508F5AE1227E984D5818C7BB1C65CDE3A` |
| [InterfaceDB.Storage.SegmentCore](https://www.nuget.org/packages/InterfaceDB.Storage.SegmentCore/1.0.0-preview.19) | `D646A92368A7D8990479CD1702F00DA799B0F48B60308294347062CBF702BA99` |
| [InterfaceDB.Authentication](https://www.nuget.org/packages/InterfaceDB.Authentication/1.0.0-preview.19) | `73DC6D8CD477A7FE2C1775F6C27938AC4192B1518EED5241D9D0CC29E2CB884C` |
| [InterfaceDB.Transport](https://www.nuget.org/packages/InterfaceDB.Transport/1.0.0-preview.19) | `0AE2515CF13A1F5428E54FD6A40A5F57D57FC964B03218A7BC69DE60F95BA84D` |
| [InterfaceDB.Repositories](https://www.nuget.org/packages/InterfaceDB.Repositories/1.0.0-preview.19) | `1203C01B2ABF32EA13B953CF10D45212B6081864985BA7CFEECE86C1445BF391` |
| [InterfaceDB.ConflictResolution](https://www.nuget.org/packages/InterfaceDB.ConflictResolution/1.0.0-preview.19) | `0C8854390675A6389CFC36D26A3CF1BF3F7D69C9116F6EB76B9ED60D2CF9E1B9` |
| [InterfaceDB.Transport.Repositories](https://www.nuget.org/packages/InterfaceDB.Transport.Repositories/1.0.0-preview.19) | `09F77108B0FBCC09DE390F2594970AAA5D4392C0F2F0783A35FC3DDA4BF1D6B7` |
| [InterfaceDB.Transport.Atlas](https://www.nuget.org/packages/InterfaceDB.Transport.Atlas/1.0.0-preview.19) | `03D97E1BBBE65415B05EB3569ABC5C20EE971D0961B37F1AEC51579444354379` |
| [InterfaceDB.Storage.Atlas](https://www.nuget.org/packages/InterfaceDB.Storage.Atlas/1.0.0-preview.19) | `0A07C1338A1A9DCA6C4488951B2E48004CD9D8F65D58C18F4BDC7803E11C80C2` |
| [InterfaceDB.Serialization.Protobuf](https://www.nuget.org/packages/InterfaceDB.Serialization.Protobuf/1.0.0-preview.19) | `3F0A2407060B213C1BF66F65DEC2584B367D2D127FECAAB9AFF1B0480FFFC626` |
