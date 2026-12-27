# InterfaceDB.Transport.Repositories

Connect local and remote InterfaceDB repositories to server-managed storage over TLS. Relay peer updates and handle synchronization through the TCP adapters.

[Connect a client](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/guide/connect.md) · [Scope the replica](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/guide/scope.md)

```powershell
dotnet add package InterfaceDB.Transport.Repositories --version 1.0.0-preview.24
```

Review [server-side search](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/tcp-repository.md#server-side-search) and [index persistence](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/local-search-indexes.md) separately from client-owned subscriptions and synchronization. Reconnect to refresh signed setups after the coordinated upgrade.

Upgrade synchronized clients and hosts together for typed leases using `idb-lease/7`. Protected records still use [record protocol v2](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/tcp-record-access.md). Synchronize pending changes before upgrading.

Managed repositories can isolate device caches by account and approved dataset. Read the [upgrade steps](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/scoped-encryption.md#upgrade-an-existing-store) before changing key configuration.

See the [integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/server-managed-setups.md).

## Moving from source references

For compatibility this MIT package retains assembly `InterfaceDB.Commercial.Transport.dll` and existing
namespaces, including `Idb.Transport.Repositories`. Remove former source or DLL references when adopting the package so the same assembly loads only once.

Register implementations through dependency injection. Application services can keep using the repository and serializer interfaces. The TCP adapter uses the configured envelope serializer.

## Versions and support

Use matching InterfaceDB package versions. [Preview.24 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/preview24-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/README.md)

InterfaceDB runs on managed .NET 10. The project plans future Rust engine work. Long-term C# support remains undecided, with no retirement date set.

[MIT license](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE) · [Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
