<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Contributing To InterfaceDB

Thank you for helping improve InterfaceDB.

## Before Starting

Read the [licensing guide](documentation/licensing.md) before submitting code.
Review [file notices](NOTICE.md) and run `./Scripts/Test-LicenseNotices.ps1` from the repository root.
Preserve existing notices and identify third-party material and its license before adding headers.
Keep credit out of prompts and generated user content.

- Read [Why InterfaceDB](documentation/why-interfacedb.md) and [Architecture](documentation/architecture.md).
- Keep application-facing APIs interface-first and provider-neutral.
- Open an issue for public API changes, storage format changes, or durability changes before implementing them.
- Report security problems privately through [SECURITY.md](SECURITY.md).

## Local Verification

Use the .NET 10 SDK, Git and PowerShell 7. From the repository root, run the
affected tests after each change. The default compares the working tree to HEAD,
including staged edits, deletions, both paths of renames and new untracked files.

```powershell
./Scripts/Test-Changed.ps1 -List
./Scripts/Test-Changed.ps1
./Scripts/Test-Changed.ps1 -Watch
./Scripts/Test-Changed.ps1 -Base origin/main -List
./Scripts/Test-Changed.ps1 -Paths 'Idb.Analyzers/OrdinalSearchAnalyzer.cs','InterfaceDb.Tests/IndexedReadWindowTests.cs'
```

Use `-Paths` for just the files in your current change when you have unrelated edits.
Use `-Watch` during development. It starts with the Git comparison, then groups
save events and queues edits made during a run. Ctrl+C stops it. Combine it with
`-List` to watch selections without building. Use `-Verbose` to display long lists.
The runner builds the selected test projects in Release, prints one summary per
test command and cleans its temporary results. It checks the executed method
names against every exact filter, including filters split across multiple commands.
A failed build, any mismatch in a filtered run or zero matching tests
fails a one-off run. Watch mode reports the error and stays available for the next edit.

[The area map](Scripts/TestAreas.psd1) matches production paths in order. Update
it with the tests that cover each new feature. The runner combines the matches
across files. For example, an index edit selects the core index tests and the
relevant SegmentCore and Atlas cases. A RadixForge version bump alone uses
that same selection. If either project has other changes, it keeps its broader
coverage. A test file edit selects the exact namespace, class and method names
in every project compiling it, including linked sources and partial classes.
Each name includes all data rows of that method. The runner splits long filters
into smaller commands. A shared fixture or deleted file without a usable
method list selects its whole owning suite. Common build inputs and unrecognised
source paths select all standard suites. Documentation changes need no test run.
These rules estimate impact by source path and test name. Use a namespace for
each test class. Run `./Scripts/Test-Selection.ps1` after adding a module or
renaming a test to check inventories and selectors without executing test cases.
CI and package releases continue to use the unfiltered inventories.

For a complete standard verification, run the unfiltered suites and integration harness.

```powershell
dotnet restore InterfaceDB.sln
dotnet build InterfaceDB.sln -c Release --no-restore
./Scripts/Test-Selection.ps1
./Scripts/Test-AllSuites.ps1
dotnet run -c Release --no-build --project InterfaceDb.IntegrationTests
```

CI checks the full standard inventory. The [NuGet release](documentation/releasing.md)
also requires the separate Docker and Keycloak suites. Register every new test
project in exactly one of `Scripts/TestProjects.json` and `Scripts/ContainerTestProjects.json`.

Add or update tests for every behavioral change. Storage protocol changes require
the cross-process/recovery harness and the quick production gate.

```powershell
.\Scripts\Test-ProductionGate.ps1 -Quick
```

## Performance Changes

State the hypothesis before changing a hot path. Compare before and after on the same machine, runtime, power plan, disk, cache mode, durability mode, record count, and workload.

For SQL comparisons, include SQL-to-object mapping and complete result materialization. Use one transaction boundary per InterfaceDB operation unless the InterfaceDB API being compared also supplies a batch transaction. Validate counts, checksums, final data, reopen behavior, and recovery—not only elapsed time.

Do not commit generated `TestResults`, traces, or BenchmarkDotNet output. Promote reviewed measurements to [Current Performance Results](documentation/performance-results.md).

## Pull Requests

- Keep the change focused and explain user-visible behavior.
- Call out compatibility, storage-format, security, and durability effects.
- Include the verification commands and results.
- Update README/documentation when public behavior changes.
- Do not include secrets, personal paths, production data, or connection strings.
