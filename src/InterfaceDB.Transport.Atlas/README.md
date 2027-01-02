<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.Transport.Atlas

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

**Preview.25**

Rebuild managed Atlas registration alongside the transport and storage packages. Test recovery on a separate copy before switching.

Register Atlas storage in a server-managed InterfaceDB setup. Use this adapter when a managed TCP service needs an Atlas provider.

[Choose storage](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/storage.md) · [Managed setup](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/server-managed-setups.md)

```powershell
dotnet add package InterfaceDB.Transport.Atlas --version 1.0.0-preview.25
```

For a trusted host, choose [server-side search](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/tcp-repository.md#server-side-search) per alias. The [host index checkpoint](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/local-search-indexes.md#tcp-host) is independent of the Atlas data store and embedded catalogs.

Use the server-approved account and dataset to open an isolated Atlas cache. See [managed cache encryption](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/scoped-encryption.md#use-a-managed-cache).

See the [integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/server-managed-setups.md).

## Moving from source references

This package retains the assembly name `InterfaceDB.Commercial.Transport.Atlas.dll`. Use `InterfaceDB.Networking.Tcp.Managed.Atlas` and the [namespace guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/namespace-hierarchy.md) for the new imports. Remove earlier source or DLL references, then rebuild consumers together.

Register implementations through dependency injection. Application services can keep using the repository and serializer interfaces. The TCP adapter uses the configured envelope serializer.

## Versions and support

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/README.md)

InterfaceDB runs on managed .NET 10.

[Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
