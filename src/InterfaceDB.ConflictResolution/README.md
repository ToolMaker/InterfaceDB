<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.ConflictResolution

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

**Preview.25**

Rebuild three-way merge integrations for the InterfaceDB namespaces. Preserve the original, local and remote versions of outstanding edits.

Resolve conflicting edits with a three-way merge using the retained original, the latest saved record and the user’s changes.

[Edit an order](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/orders.md) · [Retained editing](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/retained-editing.md)

```powershell
dotnet add package InterfaceDB.ConflictResolution --version 1.0.0-preview.25
```

Enable retained editing before starting a merge. Strict revision checks remain the default. Your application decides how to handle a conflict left unresolved by a strategy.

See the [integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/conflict-resolution.md).

## Moving from source references

This package retains the assembly name `InterfaceDB.Commercial.ConflictResolution.dll`. Use `InterfaceDB.Repositories.Conflicts` and the [namespace guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/namespace-hierarchy.md) for the new imports. Remove earlier source or DLL references, then rebuild consumers together.

Register implementations through dependency injection. Application services can keep using the repository and serializer interfaces.

## Versions and support

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/README.md)

InterfaceDB runs on managed .NET 10.

[Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
