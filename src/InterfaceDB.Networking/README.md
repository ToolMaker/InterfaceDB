# InterfaceDB.Networking

> **Project direction.** This preview runs on managed .NET 10. We plan to move engine development to Rust.
> Long-term support for this C# repository is undecided. No retirement date has been set.
> See the [preview.22 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.22/documentation/preview22-release-notes.md).

Common .NET 10 routing contracts, measurement helpers, forwarding tables and group handover for InterfaceDB. Applications normally install one of the following packages. Each brings in this library and the matching `InterfaceDB` core.

| Package | Who can forward messages | Registration |
| --- | --- | --- |
| `InterfaceDB.Networking.P2P` | Approved infrastructure and consenting peers on opted-in streams | `AddInterfaceDbP2PNetworking()` |
| `InterfaceDB.Networking.DynamicServers` | Workers started by the manager on approved server sites | `AddInterfaceDbDynamicServers()` |

The direct manager in the core package remains available through `AddInterfaceDbNetworking()`. Installing a library starts no background services or network traffic. Choose one manager per service provider.

For applications upgrading from local networking preview 2, change the application reference to `InterfaceDB.Networking.P2P`. The earlier `AddInterfaceDbAdaptiveNetworking()` call remains available there. The shared package alone contains no peer relay manager.

See the [integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.22/documentation/network-managers.md) for deployment responsibilities and examples.
