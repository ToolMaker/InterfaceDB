# Security validation, 14 December 2026

This report covers the five [pre-stable security items](roadmaps.md#pre-stable-security-hardening) in the working tree based on `98904da`. It describes changes made **after** the preview.19 release. Local packages retained the existing preview version for testing. No repository tag, workflow dispatch or NuGet publication was part of this check.

## Results

Release configuration, .NET SDK 10.0.403, native Windows x64 and Ubuntu 24.04 x64 under WSL2. Linux used a non-root user and a private filesystem. Both ran the same source and all eleven [test projects](../Scripts/TestProjects.json). The table counts one final run per platform, excluding targeted reruns and external qualification checks.

| Test suite | Windows passed | Windows skipped | Linux passed | Linux skipped |
| --- | ---: | ---: | ---: | ---: |
| Core | 524 | 10 | 532 | 2 |
| Analyzers | 31 | 0 | 31 | 0 |
| SegmentCore | 242 | 2 | 244 | 0 |
| Authentication | 86 | 0 | 86 | 0 |
| TCP transport | 311 | 0 | 311 | 0 |
| Repositories | 49 | 0 | 49 | 0 |
| Conflict resolution | 30 | 0 | 30 | 0 |
| Storage migrations | 95 | 1 | 96 | 0 |
| Atlas and shared security tests | 189 | 0 | 189 | 0 |
| Synchronized transport repositories | 371 | 0 | 369 | 2 |
| Protobuf | 52 | 0 | 52 | 0 |
| **Total** | **1,980** | **13** | **1,989** | **4** |

Both runs had **zero failures**. The integration harness, materialization self-test and three-provider maintenance demo also passed on both platforms. The Windows run additionally completed the quick SegmentCore production pilot, 200-record repository smoke matrix and 32-record SegmentCore review smoke check. These are correctness checks and give no basis for a throughput claim.

- Windows skipped eight Unix permission cases, two case-sensitive path cases and three symlink cases. Windows junction, hard-link and parent replacement cases ran. Linux exercised the symlink cases.
- Linux skipped Windows-specific rename, physical deletion, journal retry and registration retry cases.
- A previous Windows run encountered the already tracked intermittent access-denied failure in `Peer_FromNowReconnectUsesIndependentResumeMode`. The focused rerun of all three parameter combinations and two subsequent full runs passed. The underlying Windows File publication issue remains separate from these changes.
- No live identity provider, cloud deployment or user store was required. Two existing obsolete API warnings concern tests of the legacy revision generator.

## Controls and evidence

### Transfers

[SegmentCore restore tests](../InterfaceDB.Storage.SegmentCore.Tests/SegmentCoreStoreTests.cs) cover linked paths, swapped directories, hard-linked files, unknown manifest entries, missing transaction data, a competing destination, quota errors and unexpected staging entries. SegmentCore only publishes files admitted by its manifest. Extra source files remain outside the destination.

[Atlas tests](../tests/InterfaceDB.Storage.Atlas.Tests/SecurityHardeningTests.cs) reject an empty or incomplete backup, an unrecognized entry and damage to required metadata. Both providers reject a late in-place content change during the final directory flush, including an unchanged length. In both cases the negative control accepted the mutation before the final digest check was added.

[Process-stop tests](../tests/InterfaceDB.Storage.Atlas.Tests/HybridRecoveryTests.cs) terminate a separate restore process before publication. Neither provider exposed an incomplete destination. A fresh operation recovered the expected data without deleting the earlier process's private workspace. This exercises process death. Sudden power loss and device write-cache behavior require separate physical qualification.

Both providers ran reserve checks and deterministic late-flush failures with a platform-specific disk-full error. A separate Linux capacity exercise used a 1 MiB private memory filesystem with 16 records of 128 KiB each. Default admission rejected the restore. With admission disabled **only for this isolated test**, both engines reached operating-system error 28, left no published or staged entries and restored successfully to a normal destination. That check is outside the suite totals. No real Windows volume was filled. Use an isolated, capacity-limited test volume before claiming equivalent Windows device qualification.

### Independent record verification

[Rollback tests](../tests/InterfaceDB.Storage.Atlas.Tests/RecordRollbackTests.cs) exercise encrypted updates, deletion, old-value replay after reopening, rotation, missing and altered verification state, overlap with the data directory, concurrent access and post-commit acknowledgment failure. File editing additionally checks an original retained snapshot while a later committed value exists. Regular repository registrations can enroll a verified copy and continue writing. All three registrations reject a conflicting policy override, including a later keyed service replacement. The [TCP policy tests](../InterfaceDB.Transport.Tests/TcpRepositorySerializerTests.cs) reject an unenforceable local witness on a remote repository.

This is an opt-in local control. Evidence depends on an independent, trusted witness and does not prove that a scan returned every expected key. See [deployment and recovery](security-maintenance.md#detecting-a-replay-at-the-same-key).

### Offline inventory and conversion

[Conversion checks](../tests/InterfaceDB.Storage.Atlas.Tests/LegacyStoreMigrationTests.cs) cover historical ciphertext, encrypted fields, explicit implementation enrollment, mixed unreadable input, redacted per-record reports, unchanged source files, changed inventory, cancellation and an interrupted or damaged output. The staged inventory and bytes are checked before and after witness enrollment. Two negative controls demonstrated that a same-size edit or an extra file during enrollment could previously get through. Both now stop publication. The extra file is left for operator review. The packaged command-line inventory and conversion paths were exercised separately on all three providers. An incorrect digest produced no destination. With the approved digest the records reopened with the expected bytes. The [Protobuf test project](../tests/InterfaceDB.Serialization.Protobuf.Tests/SerializerTests.cs) also exercises conversion with its typed serializer.

### Release checks

- The solution restore and standalone repository benchmark restore used direct and transitive NuGet audit with warnings NU1900–NU1905 treated as errors. The Windows advisory listing covered 38 solution projects and reported no vulnerable packages. Linux used a local dependency feed. An advisory result is a point-in-time check.
- The [CI](../.github/workflows/ci.yml) and [release](../.github/workflows/release.yml) workflow files parsed successfully. External action references matched the upstream commits for the indicated releases. The source guard accepted a full SHA and rejected a release tag, two branch names, a short SHA and `latest` in separate block-style workflow fixtures. Checkout credentials are not persisted.
- Version, public source and package-boundary checks passed. Each platform produced ten packages. A clean consumer with exact package versions restored them, verified local archive hashes and ran the relationships sample. A second consumer referenced only the two storage packages and verified the maintenance demo using the transitive core library. Windows used the repository's PowerShell package checks. Linux used equivalent local package and sample runs without contacting NuGet.
- These local checks do not exercise a GitHub-hosted runner, obtain an OIDC token or authorize a release. See the [maintenance guide](security-maintenance.md) for compatibility, permissions and incident recovery.

## Reproduction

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
