# InterfaceDB.Networking

Share routing contracts, measurements and group state between InterfaceDB network managers. Use with a routing strategy for peer or managed-server connections.

Choose a routing package. Each includes this library and the matching `InterfaceDB` core.

| Package | Who can forward messages | Registration |
| --- | --- | --- |
| `InterfaceDB.Networking.P2P` | Approved infrastructure and consenting peers on opted-in streams | `AddInterfaceDbP2PNetworking()` |
| `InterfaceDB.Networking.DynamicServers` | Workers started by the manager on approved server sites | `AddInterfaceDbDynamicServers()` |

The direct manager in the core package remains available through `AddInterfaceDbNetworking()`. Installing a library starts no background services or network traffic. Choose one manager per service provider.

For applications upgrading from local networking preview 2, change the application reference to `InterfaceDB.Networking.P2P`. The earlier `AddInterfaceDbAdaptiveNetworking()` call remains available there. The shared package alone contains no peer relay manager.

See the [integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/network-managers.md) for deployment responsibilities and examples.

## Versions and support

Use matching InterfaceDB package versions. [Preview.23 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/README.md)

InterfaceDB runs on managed .NET 10. The project plans future Rust engine work. Long-term C# support remains undecided, with no retirement date set.

[MIT license](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE) · [Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
