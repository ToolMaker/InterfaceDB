<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.Repositories

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

**Preview.25**

Use the updated repository contracts for local and remote stores. Finish synchronization and preserve pending edits before upgrading.

Combine local and remote InterfaceDB repositories, synchronize offline edits, replicate records between peers or migrate an existing store between providers.

[Select a repository](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/connect.md) · [Move data between providers](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/storage-migration.md)

```powershell
dotnet add package InterfaceDB.Repositories --version 1.0.0-preview.25
```

[Local-first and remote-first](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/local-remote-repositories.md) determine record synchronization. [Saving a search index](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/local-search-indexes.md) is an independent restart optimization. Drain pending edits, check the [current store formats](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/current-runtime.md) and upgrade all typed TCP clients and hosts together.

For managed synchronization, pair with InterfaceDB.Transport.Repositories. See [account separation and offline edits](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/repository-access.md#what-reaches-the-device).

See the [integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/local-remote-repositories.md).

## Moving from source references

This package retains the assembly name `InterfaceDB.Commercial.Repositories.dll`. Use `InterfaceDB.Repositories.Resilient` and the [namespace guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/namespace-hierarchy.md) for the new imports. Remove earlier source or DLL references, then rebuild consumers together.

Register implementations through dependency injection. Application services can keep using the repository and serializer interfaces.

## Versions and support

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/README.md)

InterfaceDB runs on managed .NET 10.

[Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
