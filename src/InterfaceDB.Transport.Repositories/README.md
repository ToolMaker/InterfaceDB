<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.Transport.Repositories

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

**Preview.25**

Rebuild local and remote integrations with matching transport and repository packages. Synchronize pending edits before switching endpoints.

Connect local and remote InterfaceDB repositories to server-managed storage over TLS. Relay peer updates and handle synchronization through the TCP adapters.

[Connect a client](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/connect.md) · [Scope the replica](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/scope.md)

```powershell
dotnet add package InterfaceDB.Transport.Repositories --version 1.0.0-preview.25
```

Review [server-side search](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/tcp-repository.md#server-side-search) and [index persistence](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/local-search-indexes.md) separately from client-owned subscriptions and synchronization. Reconnect to refresh signed setups after the coordinated upgrade.

Upgrade synchronized clients and hosts together for typed leases using `idb-lease/7`. Protected records still use [record protocol v2](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/tcp-record-access.md). Synchronize pending changes before upgrading.

Managed repositories can isolate device caches by account and approved dataset. Read the [upgrade steps](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/scoped-encryption.md#upgrade-an-existing-store) before changing key configuration.

See the [integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/server-managed-setups.md).

## Moving from source references

This package retains the assembly name `InterfaceDB.Commercial.Transport.dll`. Use `InterfaceDB.Networking.Tcp.Managed` and the [namespace guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/namespace-hierarchy.md) for the new imports. Remove earlier source or DLL references, then rebuild consumers together.

Register implementations through dependency injection. Application services can keep using the repository and serializer interfaces. The TCP adapter uses the configured envelope serializer.

## Versions and support

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/README.md)

InterfaceDB runs on managed .NET 10.

[Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
