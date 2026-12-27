# Security validation, 14 December 2026

This report covers the five [pre-stable security items](roadmaps.md#pre-stable-security-hardening) based on `98904da` and the [follow-up to the review](#follow-up-to-the-review-of-8a22d8e) of `8a22d8e`. It describes changes made **after** the preview.19 release. Local packages retained the existing preview version for testing. No repository tag, workflow dispatch or NuGet publication was part of this check.

## Results

Release configuration, .NET SDK 10.0.403, native Windows x64 and Ubuntu 24.04 x64 under WSL2. Linux used a non-root user and a private filesystem. Both ran the same source and all eleven [test projects](../Scripts/TestProjects.json). The table counts one final run per platform, excluding targeted reruns and external qualification checks.

| Test suite | Windows passed | Windows skipped | Linux passed | Linux skipped |
| --- | ---: | ---: | ---: | ---: |
| Core | 538 | 12 | 547 | 3 |
| Analyzers | 31 | 0 | 31 | 0 |
| SegmentCore | 242 | 2 | 244 | 0 |
| Authentication | 86 | 0 | 86 | 0 |
| TCP transport | 311 | 0 | 311 | 0 |
| Repositories | 49 | 0 | 49 | 0 |
| Conflict resolution | 30 | 0 | 30 | 0 |
| Storage migrations | 95 | 1 | 96 | 0 |
| Atlas and shared security tests | 193 | 0 | 193 | 0 |
| Synchronized transport repositories | 371 | 0 | 369 | 2 |
| Protobuf | 52 | 0 | 52 | 0 |
| **Total** | **1,998** | **15** | **2,008** | **5** |

Both runs had **zero failures**. The integration harness, materialization self-test and three-provider maintenance demo also passed on both platforms. The Windows run additionally completed the quick SegmentCore production pilot, 200-record repository smoke matrix and 32-record SegmentCore review smoke check. These are correctness checks and give no basis for a throughput claim.

- Windows skipped eight Unix permission cases, one Linux FIFO case, two case-sensitive path cases and four symlink cases. Windows junction, hard-link and parent replacement cases ran. Linux exercised the symlink cases.
- Linux skipped Windows-specific rename, physical deletion, access control, journal retry and registration retry cases.
- The first Linux follow-up run recorded 16 flushes for 16 transactions in `MutationWal_ConcurrentTransactionsShareDurabilityFlushes`. It expected some sharing. The test, SegmentCore store implementation and transaction log were byte-identical on both builds. The test then passed 10/10 isolated runs on each build and both subsequent full Linux runs. The original assertion is unchanged. The cause of the intermittent result remains unconfirmed.
- A previous Windows run encountered the already tracked intermittent access-denied failure in `Peer_FromNowReconnectUsesIndependentResumeMode`. The focused rerun of all three parameter combinations and two subsequent full runs passed. The underlying Windows File publication issue remains separate from these changes.
- No live identity provider, cloud deployment or user store was required. Two existing obsolete API warnings concern tests of the legacy revision generator.

## Controls and evidence

### Follow-up to the review of `8a22d8e`

- **File witness.** [File I/O tests](../InterfaceDb.Tests/RollbackAnchorIoTests.cs) and the [parent-link test](../tests/InterfaceDB.Storage.Atlas.Tests/SecurityHardeningTests.cs) cover replacement of the parent or file, a link back to the original parent, multiple hard links, a Linux FIFO, and a symbolic link to the original file. A supported adapter resolves the trusted parent and opens the leaf relative to its handle. It admits only ordinary single-link files. Windows checks reparse points along the parent path and on the leaf. Linux inspects the no-follow descriptor before reopening it for I/O. A replaced parent containing the same file previously passed verification on both platforms.
- **Concurrent reads.** With another reader holding the file, the previous implementation waited five seconds and failed on both platforms. Shared reads now succeed. An exclusive holder suspends an asynchronous read until release, cancellation or timeout. Commits retain exclusive access through comparison and durable acknowledgment. [Process tests](../InterfaceDb.Tests/FileLeaseProcessTests.cs) cover a second process committing, stale verification, rejected stale writes and disabled .NET file locking. [Provider tests](../tests/InterfaceDB.Storage.Atlas.Tests/RecordRollbackTests.cs) exercise asynchronous dispatch, batch verification including absent keys, unavailable witnesses and compatibility with synchronous implementations.
- **Native transfers.** Linux directory-relative operations pass safe handles into native calls. The native transfer adapter is selected only for x86, x64, Arm and Arm64 on Linux. The portable adapter remains available for transfers under exclusive control. It rejects file witnesses. Only x64 ran here.
- **Windows permissions and offline staging.** [Transfer tests](../InterfaceDb.Tests/TransferBoundaryTests.cs) inspect the published Windows folder and file, reject pre-existing staging entries, exercise nested and empty files and preserve unknown replacements during cleanup. A pre-existing staging directory used to be accepted on both platforms. A separate regression test caught cleanup incorrectly throwing after a provider replaced scratch metadata. The final implementation leaves changed files for inspection and keeps the strict publication checks. See [Windows service accounts](security-maintenance.md#windows-service-accounts).

### File witness cost on Windows

A local Release microbenchmark compared `8a22d8e` with the follow-up on the same Windows x64 machine. It provisioned 64 fingerprints in one durable commit, opened two witnesses to the same file and warmed each workload. The table reports the median of three process medians per build. Each process measured five rounds of 768 single checks, 96 eight-read calls or 32 batch calls. Times cover verification of already computed fingerprints. They exclude provider reads, encryption, object materialization and application work. Each process also checked that a deletion committed by the second witness invalidated the first instance's previous value.

| Work per call | Earlier | Follow-up |
| --- | ---: | ---: |
| One current fingerprint | 0.091 ms | 0.135 ms |
| Eight parallel checks on one instance | 1.140 ms | 0.756 ms |
| Eight parallel checks split over two instances | 5.265 ms | 0.728 ms |
| 64 fingerprints, previously checked separately, now one batch | 5.464 ms | 0.136 ms |

The isolated single check cost about 44 µs more with the additional directory and handle checks. Parallel reads and batching benefited from shared access. The two-instance case ran in one process. The separate process test checks correctness only. Filesystem, path depth and scheduling affect these results.

### Transfers

[SegmentCore restore tests](../InterfaceDB.Storage.SegmentCore.Tests/SegmentCoreStoreTests.cs) cover linked paths, swapped directories, hard-linked files, unknown manifest entries, missing transaction data, a competing destination, quota errors and unexpected staging entries. SegmentCore only publishes files admitted by its manifest. Extra source files remain outside the destination.

[Atlas tests](../tests/InterfaceDB.Storage.Atlas.Tests/SecurityHardeningTests.cs) reject an empty or incomplete backup, an unrecognized entry and damage to required metadata. Both providers reject a late in-place content change during the final directory flush, including an unchanged length. In both cases the negative control accepted the mutation before the final digest check was added.

[Process-stop tests](../tests/InterfaceDB.Storage.Atlas.Tests/HybridRecoveryTests.cs) terminate a separate restore process before publication. Neither provider exposed an incomplete destination. A fresh operation recovered the expected data without deleting the earlier process's private workspace. This exercises process death. Sudden power loss and device write-cache behavior require separate physical qualification.

Both providers ran reserve checks and deterministic late-flush failures with a platform-specific disk-full error. A separate Linux capacity exercise used a 1 MiB private memory filesystem with 16 records of 128 KiB each. Default admission rejected the restore. With admission disabled **only for this isolated test**, both engines reached operating-system error 28, left no published or staged entries and restored successfully to a normal destination. That check is outside the suite totals. No real Windows volume was filled. Use an isolated, capacity-limited test volume before claiming equivalent Windows device qualification.

### Independent record verification

[Rollback tests](../tests/InterfaceDB.Storage.Atlas.Tests/RecordRollbackTests.cs) exercise encrypted updates, deletion, old-value replay after reopening, rotation, missing and altered verification state, overlap with the data directory, concurrent access and post-commit acknowledgment failure. File editing additionally checks an original retained snapshot while a later committed value exists. Regular repository registrations can enroll a verified copy and continue writing. All three registrations reject a conflicting policy override, including a later keyed service replacement. The [TCP policy tests](../InterfaceDB.Transport.Tests/TcpRepositorySerializerTests.cs) reject an unenforceable local witness on a remote repository.

This is an opt-in local control. Evidence depends on an independent, trusted witness and does not prove that a scan returned every expected key. See [deployment and recovery](security-maintenance.md#detecting-a-replay-at-the-same-key).

### Offline inventory and conversion

[Conversion checks](https://github.com/ToolMaker/InterfaceDB/blob/18e465b92c5f8e54a83b5515fd54c2dd819803bc/tests/InterfaceDB.Storage.Atlas.Tests/LegacyStoreMigrationTests.cs) cover historical ciphertext, encrypted fields, explicit implementation enrollment, mixed unreadable input, redacted per-record reports, unchanged source files, changed inventory, cancellation and an interrupted or damaged output. The staged inventory and bytes are checked before and after witness enrollment. Two negative controls demonstrated that a same-size edit or an extra file during enrollment could previously get through. Both now stop publication. The extra file is left for operator review. The packaged command-line inventory and conversion paths were exercised separately on all three providers. An incorrect digest produced no destination. With the approved digest the records reopened with the expected bytes. The [Protobuf test project](https://github.com/ToolMaker/InterfaceDB/blob/18e465b92c5f8e54a83b5515fd54c2dd819803bc/tests/InterfaceDB.Serialization.Protobuf.Tests/SerializerTests.cs) also exercises conversion with its typed serializer.

### Release checks

- The solution restore and standalone repository benchmark restore used direct and transitive NuGet audit with warnings NU1900–NU1905 treated as errors. The Windows advisory listing covered 38 solution projects and reported no vulnerable packages. Linux used a local dependency feed. An advisory result is a point-in-time check.
- The [CI](../.github/workflows/ci.yml) and [release](../.github/workflows/release.yml) workflow files parsed successfully. External action references matched the upstream commits for the indicated releases. The source guard accepted a full SHA and rejected a release tag, two branch names, a short SHA and `latest` in separate block-style workflow fixtures. Checkout credentials are not persisted.
- Version, public source and package-boundary checks passed. Each platform produced ten packages. A clean consumer with exact package versions restored them, verified local archive hashes and ran the relationships sample. A second consumer referenced only the two storage packages and verified the maintenance demo using the transitive core library. Windows used the repository's PowerShell package checks. Linux used equivalent local package and sample runs without contacting NuGet.
- These local checks do not exercise a GitHub-hosted runner, obtain an OIDC token or authorize a release. See the [maintenance guide](security-maintenance.md) for compatibility, permissions and incident recovery.

## Reproduction

These checks describe the recorded revision. Use [the matching source tree](https://github.com/ToolMaker/InterfaceDB/tree/18e465b92c5f8e54a83b5515fd54c2dd819803bc) to reproduce them. For the current source build, see the [deployment requirements](current-runtime.md).

Use a clean checkout with the matching .NET SDK. Set the test process's temporary directory to a private scratch area with adequate space and use a fresh, empty local package directory. The following commands run the main local verification on Windows with PowerShell 7. Run each step only after the previous one succeeds.

```powershell
dotnet restore InterfaceDB.sln -p:NuGetAudit=true -p:NuGetAuditMode=all -warnaserror:NU1900,NU1901,NU1902,NU1903,NU1904,NU1905
dotnet list InterfaceDB.sln package --vulnerable --include-transitive --no-restore
dotnet build InterfaceDB.sln -c Release --no-restore -warnaserror:CS9057
./Scripts/Test-AllSuites.ps1
dotnet run -c Release --no-build --no-restore --project InterfaceDb.IntegrationTests
dotnet run -c Release --no-build --no-restore --project StorageBenchmarks.Transactions -- --materialization-self-test
dotnet run -c Release --no-build --no-restore --project samples/InterfaceDB.LegacyMaintenance -- demo
./Scripts/Test-PublicSourceBoundary.ps1
./Scripts/Pack-PublicPackages.ps1
./Scripts/Test-PublicPackageBoundary.ps1
./Scripts/Test-PackageConsumer.ps1
```

Platform claims remain limited to the tested configurations. Other filesystems, Android and Apple devices, physical power loss, and sustained application workloads still need qualification.
