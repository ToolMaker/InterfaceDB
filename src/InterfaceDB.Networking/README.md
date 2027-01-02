<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.Networking

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

**Preview.25**

Rebuild custom routing integrations with the updated InterfaceDB namespaces. Align shared contracts and strategy packages.

Share routing contracts, measurements and group state between InterfaceDB network managers. Use with a routing strategy for peer or managed-server connections.

Choose a routing package. Each includes this library and the matching `InterfaceDB` core.

| Package | Who can forward messages | Registration |
| --- | --- | --- |
| `InterfaceDB.Networking.P2P` | Approved infrastructure and consenting peers on opted-in streams | `AddInterfaceDbP2PNetworking()` |
| `InterfaceDB.Networking.DynamicServers` | Workers started by the manager on approved server sites | `AddInterfaceDbDynamicServers()` |

The direct manager in the core package remains available through `AddInterfaceDbNetworking()`. Installing a library starts no background services or network traffic. Choose one manager per service provider.

Peer relay management requires `InterfaceDB.Networking.P2P` and the `AddInterfaceDbP2PNetworking()` registration.

See the [integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/network-managers.md) for deployment responsibilities and examples.

## Versions and support

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/README.md)

InterfaceDB runs on managed .NET 10.

[Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
