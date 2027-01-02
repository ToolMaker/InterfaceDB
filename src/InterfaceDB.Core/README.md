<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.Core

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

**Preview.25**

Managed indexes use the updated shared contracts and RadixForge integration. Rebuild custom index providers with the matching abstractions.

Managed index, ordered read and revision services for InterfaceDB. This engine dependency includes the RadixForge text index integration.

Applications using the .NET repository API can continue to reference [InterfaceDB](https://www.nuget.org/packages/InterfaceDB). NuGet resolves this module automatically.

`ManagedPropertyIndexFactory` supplies [property indexes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/indexes.md), including RadixForge prefix and suffix paths. Choose modes independently of the in-memory row repository and restart policy.

Preview.25 requires [RadixForge 10.8.0](https://www.nuget.org/packages/RadixForge/10.8.0) or later. Update direct pins and rebuild the application and any libraries that call RadixForge. Its snapshot methods now require an explicit collection type or factory. The published preview.24 used RadixForge 1.2.0.

Prefix, suffix and substring lookups return independent, case-sensitive sets of physical keys. RadixForge fills the final set directly. Range queries still use a visitor to select physical keys from range entries.

See the [module guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/engine-modules.md) for dependency boundaries and integration details.

## Versions and support

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/README.md)

InterfaceDB runs on managed .NET 10.

[Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
