<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.Storage.Atlas

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

**Preview.25**

Single writes can opt into earlier acknowledgement. The default waits for flush. Preserve the routing configuration and test recovery on a copy.

Partition InterfaceDB records by key prefix across storage groups. Atlas supports durable writes, transactions and independent maintenance behind the typed repository.

[Choose storage](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/storage.md) · [Migrate existing data](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/migrate.md)

```powershell
dotnet add package InterfaceDB.Storage.Atlas --version 1.0.0-preview.25
```

Use the same [index declarations](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/indexes.md) as SegmentCore. Eligible stores can save a [local restart catalog](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/local-search-indexes.md). Control background writes with `SearchIndexWriteBehindInterval` or disable catalogs for memory-only indexing.

Atlas now runs independently of SegmentCore. If your code uses both providers, reference both packages explicitly.

Includes stricter backup and restore checks, optional record rollback protection and key migration. See [security maintenance](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/security-maintenance.md).

See the [integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/atlas-storage-provider.md).

## Moving from source references

This package retains the assembly name `InterfaceDB.Storage.AtlasCore.dll`. Use `InterfaceDB.Engine.Storage.Atlas` and the [namespace guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/namespace-hierarchy.md) for the new imports. Remove earlier source or DLL references, then rebuild consumers together.

Register implementations through dependency injection. Application services can keep using the repository and serializer interfaces.

## Versions and support

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/README.md)

InterfaceDB runs on managed .NET 10.

[Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
