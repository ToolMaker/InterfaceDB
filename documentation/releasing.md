# Preparing an InterfaceDB NuGet preview

All implemented modules are MIT licensed. `Scripts/PackageProjects.json` is the explicit
runtime package inventory. `Scripts/TestProjects.json` lists the standard suites and
`Scripts/ContainerTestProjects.json` lists the Linux container acceptance suites.
The local change selector has no role in selecting tests for a release.
Use the repository's `global.json` SDK. Local context, credentials, customer data and
private historical handoffs do not belong in source commits or packages.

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
4. Review staged source, new files, third-party notices and package contents. Keep MIT
   standard; sponsorship requests remain voluntary and separate.

## Validate and pack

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
inventory, coordinated versions, MIT metadata, the standard license, one expected
assembly per package and allowed dependencies/assets. Historical assembly names
containing `Commercial` are compatibility identities, not a licensing boundary.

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

Commit the complete snapshot and push for Windows/Linux CI. Once both pass, push the
authorized `v<version>` tag. The release workflow checks versions, builds, runs the standard
and container suites and the integration/smoke gates, packs the manifest and publishes with NuGet's
short-lived trusted-publishing credential.

Observe the workflow result, then verify every package version on NuGet, download and
check signatures and source-commit metadata, and rerun clean package consumers. Only then
mark publication verified. Record the runtime tag and workflow links; a later documentation
receipt commit does not move the runtime tag.
