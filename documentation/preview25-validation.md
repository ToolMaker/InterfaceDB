<!--
Copyright (c) 2027 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB 1.0.0-preview.25 release verification

[Upgrade guide](preview25-release-notes.md) · [All package IDs](../Scripts/PackageProjects.json) · [NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.25)

**All 20 .NET 10 packages are listed on NuGet.org.** Verified on 2 January 2027 UTC. Every downloaded package identifies commit [179b38411462](https://github.com/ToolMaker/InterfaceDB/commit/179b38411462dd62acf8a63e28399bfa7b479f14), the target of [v1.0.0-preview.25](https://github.com/ToolMaker/InterfaceDB/tree/v1.0.0-preview.25). The package set adds `InterfaceDB.Analytics` and `InterfaceDB.Serialization.MessagePack`. Analytics is optional. The main package brings in MessagePack.

Before upgrading, read the [new terms](licensing.md) and [compatibility guidance](preview25-release-notes.md#before-upgrading-from-preview24). The two standalone abstractions packages use MIT. The other 18 packages carry the [InterfaceDB Source-Available License 1.0](../LICENSE), including its section 1A exceptions. Rebuild applications, providers and hosts together. Test the upgrade on an isolated copy of the complete store.

## Verification runs

[Three-platform CI](https://github.com/ToolMaker/InterfaceDB/actions/runs/53256815146) passed before the release tag was pushed. The [release workflow](https://github.com/ToolMaker/InterfaceDB/actions/runs/53260969947) ran the three container projects, repeated the 16 standard suites on Linux, checked the release packages with a clean consumer and published them. Each row is a separate run. Repeated tests are counted in their own rows.

| Run | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Windows CI | 4,032 | 0 | 12 |
| Linux CI | 4,033 | 0 | 11 |
| macOS CI | 4,007 | 0 | 37 |
| Docker and Keycloak | 19 | 0 | 0 |
| Tagged Linux release | 4,033 | 0 | 11 |

The three CI jobs reported the same 4,044 tests. Every skipped test name ran on at least one other platform. The skips covered platform-specific file locking, permissions, link handling, file replacement, rollback witnesses and volume case sensitivity. The macOS job ran on Arm64. Intel Macs were outside this test matrix. File-based rollback witnesses still require a supported Windows or Linux host. See [file transfer and witness requirements](security-maintenance.md).

On Windows, the forced-exit test now checks that the previous host has released its writer handles before attempting recovery once. The production code retains exclusive writer ownership.

An [earlier, superseded run](https://github.com/ToolMaker/InterfaceDB/actions/runs/53254733971) reached its Linux timeout during the SegmentCore suite without identifying an individual test. Both Linux runs on the tagged commit completed that suite. The cause of the earlier timeout remains unconfirmed.

The integration harness and small repository workloads checked correctness. These results do not measure throughput or establish power-loss durability.

## Checks on the signed downloads

- Downloaded all 20 packages from NuGet.org, verified NuGet's repository signatures and checked each package ID, version, source commit, assembly, README, licence files, dependencies and release notes.
- Ran the clean package consumer and compiler checks on Windows. Seventeen additional tests against the signed packages covered migrations, conflict resolution, local and remote composition, TCP writes, index consistency and acknowledgement settings.
- Ran the [catalogue](examples/SourceCatalogue/Program.cs) with a package reference and all nine [order examples](examples/Orders.cs). Four examples were run again to check reopening. A separate NuGet.org-only restore fetched all 20 package versions into an empty cache and ran the catalogue. Every downloaded archive matched the hashes below.

## Upgrade checks

Fresh applications using the signed preview.24 packages saved two synthetic orders. The matching preview.25 applications reopened each store, looked up a non-ASCII value by an exact index, updated one order, checked revision advancement and deleted the other. A new process verified the edit and deletion.

| Store | MessagePack | Encrypted MessagePack | Encrypted Protobuf |
| --- | --- | --- | --- |
| File | Passed | Passed | Passed |
| Atlas | Passed | Passed | Passed |
| SegmentCore | Passed | Passed | Passed |

These nine checks used the same contract identity, schema and keys across versions. They do not establish compatibility for custom serializers, different schema layouts, older formats or mixed-version TCP deployments. Keep the original binaries, configuration, keys and a verified backup.

## Signed archive hashes

SHA-256 values apply to the exact `.nupkg` files downloaded after NuGet signing. Locally built packages can have different hashes.

| NuGet package | SHA-256 |
| --- | --- |
| [InterfaceDB](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.25) | `ebf331a1ba9a53334215a8f7caa94bfa01d2923398a3e0d728540b64c16b927d` |
| [InterfaceDB.Analytics](https://www.nuget.org/packages/InterfaceDB.Analytics/1.0.0-preview.25) | `3b38934d09c20ea63353bd1eb6b6b67b6801f6ad15d61aaced521ee15ecacd8a` |
| [InterfaceDB.Authentication](https://www.nuget.org/packages/InterfaceDB.Authentication/1.0.0-preview.25) | `a99da73e31c82af5d81332f5e74d456239e29f56b4e60b824f156d6cfe9ab4b5` |
| [InterfaceDB.ConflictResolution](https://www.nuget.org/packages/InterfaceDB.ConflictResolution/1.0.0-preview.25) | `5e282d912d26672353114a61b15d5e520aebe13851e7662d8bb6fb665975026c` |
| [InterfaceDB.Core](https://www.nuget.org/packages/InterfaceDB.Core/1.0.0-preview.25) | `949d8eb7346095aaae6ea3c1c89807258bc5c06e9a43ecc6c4921e79bed30179` |
| [InterfaceDB.Core.Abstractions](https://www.nuget.org/packages/InterfaceDB.Core.Abstractions/1.0.0-preview.25) | `f6e4c9396c22ad655d77cdb2ebf1826111d299d7a816dc7c32d67bb539bea5a4` |
| [InterfaceDB.Networking](https://www.nuget.org/packages/InterfaceDB.Networking/1.0.0-preview.25) | `7d2971dccca3d0f1234f3ad90ad486a0141dbae38de8abac9858e47ee8a58bd1` |
| [InterfaceDB.Networking.DynamicServers](https://www.nuget.org/packages/InterfaceDB.Networking.DynamicServers/1.0.0-preview.25) | `70802f10f2b619ee7b592e0073e5d4effb3ae8b002dec7a35ae5f1a0303b5d32` |
| [InterfaceDB.Networking.P2P](https://www.nuget.org/packages/InterfaceDB.Networking.P2P/1.0.0-preview.25) | `146f07c30bac52e772f67824372903da1f4ad4e940e0c0b7b71dfbdd9c14e579` |
| [InterfaceDB.Repositories](https://www.nuget.org/packages/InterfaceDB.Repositories/1.0.0-preview.25) | `48c462488135dec4442434660adacdb4a17dd3bc86bad2cf6bdd4e0e09f36226` |
| [InterfaceDB.Serialization.MessagePack](https://www.nuget.org/packages/InterfaceDB.Serialization.MessagePack/1.0.0-preview.25) | `d783ffbaaca61bcf8e02ad71b471d97693eef8d5cf6fe7ffaa135ba9dfc0ede0` |
| [InterfaceDB.Serialization.Protobuf](https://www.nuget.org/packages/InterfaceDB.Serialization.Protobuf/1.0.0-preview.25) | `d68e4e23dda20274fb9b2b85b6d0184bb12401394e30a5ea220f81869dcf5add` |
| [InterfaceDB.Storage.Abstractions](https://www.nuget.org/packages/InterfaceDB.Storage.Abstractions/1.0.0-preview.25) | `492071a376f0e1fabc217ad754ab4e7c038ec96672c65860989436f27d5569cc` |
| [InterfaceDB.Storage.Atlas](https://www.nuget.org/packages/InterfaceDB.Storage.Atlas/1.0.0-preview.25) | `13da3a986bd63084665f3dee08523cd26787046d5207a64c02d7e901d2359a45` |
| [InterfaceDB.Storage.File](https://www.nuget.org/packages/InterfaceDB.Storage.File/1.0.0-preview.25) | `97e00be5627eb0a8781229b1d788a738faaec93c2fb3191ec1012becdd118cf4` |
| [InterfaceDB.Storage.Memory](https://www.nuget.org/packages/InterfaceDB.Storage.Memory/1.0.0-preview.25) | `bf3e8f14b29065fd7e9ad560e9424f3b2f437f03519dc773a87f5877c150f67c` |
| [InterfaceDB.Storage.SegmentCore](https://www.nuget.org/packages/InterfaceDB.Storage.SegmentCore/1.0.0-preview.25) | `95a849e560e7afe89757c2cdc3abdcc244269050c11990f87c29d7b815a140a9` |
| [InterfaceDB.Transport](https://www.nuget.org/packages/InterfaceDB.Transport/1.0.0-preview.25) | `487d2131c1f5f8d3e3588bae92ead4defdc7529fe32a1fe8ab704a7dd8fdf207` |
| [InterfaceDB.Transport.Atlas](https://www.nuget.org/packages/InterfaceDB.Transport.Atlas/1.0.0-preview.25) | `c084946f23484caff894553d22463848a5d013153ca19b33fe4a4daf387c2b84` |
| [InterfaceDB.Transport.Repositories](https://www.nuget.org/packages/InterfaceDB.Transport.Repositories/1.0.0-preview.25) | `c04d9915e29a717729ceeda3ddef2fe0195d79ea8bae3b868d91cca42659408d` |
