<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Preparing an InterfaceDB NuGet release

Review the [licensing guide](licensing.md). `Scripts/PackageProjects.json` is the explicit
runtime package inventory. `Scripts/TestProjects.json` lists the standard suites and
`Scripts/ContainerTestProjects.json` lists the Linux container acceptance suites.
The local change selector has no role in selecting tests for a release.
Use the repository's `global.json` SDK. Local context, credentials, customer data and
private historical handoffs do not belong in source commits or packages.

## Package versioning

The first stable release of all InterfaceDB runtime packages will be **`10.0.0`**
(Git tag `v10.0.0`). The major number identifies the .NET 10 baseline
(`net10.0`). Keep .NET 10 support throughout the `10.x` series. Check the
package's [target frameworks](https://learn.microsoft.com/en-us/dotnet/standard/frameworks)
for the complete list of supported targets.

Published previews such as `1.0.0-preview.24` keep their original numbers and tags.
An optional release candidate such as `10.0.0-rc.1` sorts after those previews
and before `10.0.0` under [NuGet version ordering](https://learn.microsoft.com/en-us/nuget/concepts/package-versioning).
When upgrading, update the InterfaceDB packages together. A version range
restricted to `1.x` excludes `10.0.0`.

Once the [stable release checks](roadmaps.md#stable-10-release-gate) pass and
`10.0.0` ships, its public API is the baseline for [Semantic Versioning](https://semver.org/spec/v2.0.0.html).
From `10.0.0`, a compatible bug fix becomes `10.0.1` and a compatible public
feature becomes `10.1.0`. Plan major releases around changes to the minimum
supported .NET version. A breaking public API change still requires a new major
version even if the .NET target stays the same. In that case, state the actual
minimum .NET version in the release notes.

Package numbering is independent of application contract versions, storage
formats and TCP protocol versions. Check each separately when planning an upgrade.

## Prepare

1. Check the NuGet feed and Git tags; never reuse a published package version.
2. Set the same Version in every package project and update release notes, package
   READMEs, the documentation index and the package-boundary script's default version.
   Check each package's description, tags and release notes against what changed in that
   module. Keep compatibility advice for users upgrading from older versions. Update the
   [preview history](preview-history.md), the [first example](guide/getting-started.md)
   and the package references in the [runnable examples](examples/) together. Check that
   the embedded README links work on NuGet using absolute URLs. Published packages
   retain their original contents even after a GitHub documentation update.
   Review unreleased [Studio](studio.md) changes for the GitHub release summary.
   While Studio ships from source, keep its improvements separate from the
   release notes embedded in the database packages.
3. Preserve assembly and serialized type identities unless an explicit compatibility
   migration is included. Package IDs need not match assembly names.
4. Review staged source, new files, rights to contributions, dependency terms and package contents.
   Retain the original MIT notices. Announce any licensing change before distribution
   and distinguish earlier releases from the terms in the new artifacts. Check that
   any graphical products provide the required credit. Keep sponsorship voluntary.

## Validate and pack

Run `./Scripts/Test-LicenseNotices.ps1` in the checkout before building. It checks the
[notice map](../NOTICE.md) and the approved license texts. Include both root terms,
the [credits](../CREDITS.md) and applicable dependency notices when distributing a host or app.
Use a new package version for new terms. Earlier MIT packages and their tags stay unchanged.
For an optional Studio or analyzer pack, run `./Scripts/Test-PackageNotices.ps1 -PackageDirectory <folder>`
on the resulting archives as well. They remain separate from the runtime release inventory.

The commands below use the preview.24 tag and package version as an example.
Substitute the candidate's tag and version in both checks.

Run from the checkout. On Windows, put process TEMP/TMP and generated test data in a
task-owned directory beneath `C:\Temp`. Keep machine-wide settings unchanged.
Run the container checks on a Docker host with Linux containers. The tag workflow
runs these checks in a separate read-only job before the packaging job can start.

```powershell
./Scripts/Test-PublicSourceBoundary.ps1
./Scripts/Test-ReleaseVersion.ps1 -Tag v1.0.0-preview.24
dotnet restore InterfaceDB.sln
dotnet build InterfaceDB.sln -c Release --no-restore -warnaserror:CS9057
./Scripts/Test-Selection.ps1
./Scripts/Test-AllSuites.ps1
docker pull quay.io/keycloak/keycloak:26.7.1
./Scripts/Test-ContainerSuites.ps1
dotnet run -c Release --no-build --no-restore --project InterfaceDb.IntegrationTests
dotnet run -c Release --no-build --no-restore --project StorageBenchmarks.Transactions -- --materialization-self-test
dotnet run -c Release --no-build --no-restore --project StorageBenchmarks.Repository -- --smoke --records 200 --batch 32 --output artifacts/repository-smoke.json
./Scripts/Pack-PublicPackages.ps1 -OutputDirectory artifacts/packages
./Scripts/Test-PublicPackageBoundary.ps1 -Version 1.0.0-preview.24
dotnet list InterfaceDB.sln package --vulnerable --include-transitive
```

Use a fresh output directory. Package checks require exactly the packages listed in the
inventory, coordinated versions, the expected license and notices, one expected
assembly per package and allowed dependencies/assets. Historical assembly names
containing `Commercial` are compatibility identities, not a licensing boundary.

The two contract packages `InterfaceDB.Core.Abstractions` and
`InterfaceDB.Storage.Abstractions` declare the MIT expression. Other packages
declare a file license that points to the root `LICENSE` in the package.
All packages include the original `LICENSES/MIT.txt`. Check the license texts
and package READMEs. Keep published tags and packages on their original terms.

The [source check](../Scripts/Test-PublicSourceBoundary.ps1) restricts direct
serializer library references to the provider projects. The [package check](../Scripts/Test-PublicPackageBoundary.ps1)
also reads the assembly references in each DLL to catch accidental use through
transitive dependencies. Tests that construct independent format fixtures can
exercise the native libraries without adding them to any runtime project.

Consume the candidate packages from an isolated cache without runtime source project
references. Test storage/reopen, migration, conflict resolution, composition and transport.
The acceptance runner uses a unique Linux host image for all three projects and
a temporary Keycloak realm. A missing container prerequisite blocks the release.
Record skipped tests, warnings and qualifications accurately.

## Publish and verify

Commit the complete snapshot and push for Windows, Linux and macOS CI. Once all three pass, push the
authorized `v<version>` tag. The release workflow checks versions, builds, runs the standard
and container suites and the integration/smoke gates, packs the manifest and publishes with NuGet's
short-lived trusted-publishing credential.

Observe the workflow result, then verify every package version on NuGet, download and
check signatures and source-commit metadata, and rerun clean package consumers. Only then
mark publication verified. Record the runtime tag and workflow links; a later documentation
receipt commit does not move the runtime tag.
