# InterfaceDB 1.0.0-preview.22

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.22) · [Package inventory](../Scripts/PackageProjects.json) · [Validation and publication](preview22-validation.md)

## What changed

`InterfaceDB.Core` now depends on [RadixForge 1.2.0](https://www.nuget.org/packages/RadixForge/1.2.0).
It maintains the text indexes that support prefix, suffix and substring searches.
The new dependency can reuse parts of an index during compaction. InterfaceDB keeps its
existing compaction threshold and synchronous behavior. Applications need no new settings.

The release keeps .NET 10, the same 18 MIT packages and the same public repository contracts.
Storage formats, transaction and revision rules, encryption, account isolation, TCP message
formats, notifications and durability defaults are unchanged from preview.21.

## Upgrade from preview.21

1. Back up your stores and update every direct InterfaceDB reference to `1.0.0-preview.22`.
   Install only the packages you already use. Keep client and host references aligned.
2. Let NuGet resolve RadixForge through `InterfaceDB.Core`. If your app pins RadixForge
   directly or in `Directory.Packages.props`, update an older pin to `1.2.0`.
   Check the package source if you tested a prerelease build with the same version.
   The NuGet.org RadixForge 1.2.0 package identifies commit
   [d25ce78](https://github.com/ToolMaker/RadixForge/commit/d25ce78da5d877c82cfaa72a8d2a61604686c510).
3. Restore dependencies, review any lock file changes, then rebuild and redeploy your
   application with its dependency manifest. Reopen a representative copy of an existing
   store and check an indexed query, an edit and a restart. **No data migration is
   required from preview.21.**

For an app that already references InterfaceDB and SegmentCore, run these commands
in the application project directory.

```powershell
dotnet add package InterfaceDB --version 1.0.0-preview.22
dotnet add package InterfaceDB.Storage.SegmentCore --version 1.0.0-preview.22
dotnet restore
dotnet list package --include-transitive
dotnet build -c Release --no-restore
```

For earlier versions, also read the [preview.21 upgrade guide](preview21-release-notes.md#upgrade-from-preview20).
It covers the module split, provider references and earlier deployment requirements.

## Performance and limits

The [local comparison](radixforge-sql-20261221.md) holds the InterfaceDB runtime source
constant and varies RadixForge. On one Windows machine, updating 2,048 existing records
with two substring indexes took about 79–82% less time. The result depends on the workload.
Over 12 paired trials inserting 10,000 records in groups of 200 with WriteThrough,
SegmentCore with MessagePack lost 5.9% throughput and Atlas with Protobuf lost 4.9%.
The 95th percentile also rose in a separate 64-record update test. Check the batch sizes
and latency targets that matter to your application. The comparison excludes TCP and JWT.

## Development and support

Use the [local test selector](../CONTRIBUTING.md#local-verification) during development.
CI runs the full standard suites. The NuGet tag workflow also requires all three container
suites, including the Keycloak tests, before it can publish.

This is a managed .NET 10 preview. The [planned move to Rust](engine-modules.md)
has no release date. Long-term support for the C# repository remains undecided.
