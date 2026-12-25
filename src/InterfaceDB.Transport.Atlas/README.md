# InterfaceDB.Transport.Atlas

Register Atlas storage in a server-managed InterfaceDB setup. Use this adapter when a managed TCP service needs an Atlas provider.

[Choose storage](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/guide/storage.md) · [Managed setup](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/server-managed-setups.md)

```powershell
dotnet add package InterfaceDB.Transport.Atlas --version 1.0.0-preview.23
```

For a trusted host, choose [server-side search](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/tcp-repository.md#server-side-search) per alias. The [host index checkpoint](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/local-search-indexes.md#tcp-host) is independent of the Atlas data store and embedded catalogs.

Use the server-approved account and dataset to open an isolated Atlas cache. See [managed cache encryption](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/scoped-encryption.md#use-a-managed-cache).

See the [integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/server-managed-setups.md).

## Moving from source references

For compatibility this MIT package retains assembly `InterfaceDB.Commercial.Transport.Atlas.dll` and existing
namespaces, including `Idb.Commercial.Transport.Atlas`. Remove former source or DLL references when adopting the package so the same assembly loads only once.

Register implementations through dependency injection. Application services can keep using the repository and serializer interfaces. The TCP adapter uses the configured envelope serializer.

## Versions and support

Use matching InterfaceDB package versions. [Preview.23 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/README.md)

InterfaceDB runs on managed .NET 10. The project plans future Rust engine work. Long-term C# support remains undecided, with no retirement date set.

[MIT license](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE) · [Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
