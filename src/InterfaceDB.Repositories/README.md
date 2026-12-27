# InterfaceDB.Repositories

Combine local and remote InterfaceDB repositories, synchronize offline edits, replicate records between peers or migrate an existing store between providers.

[Select a repository](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/guide/connect.md) · [Move data between providers](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/storage-migration.md)

```powershell
dotnet add package InterfaceDB.Repositories --version 1.0.0-preview.24
```

[Local-first and remote-first](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/local-remote-repositories.md) determine record synchronization. [Saving a search index](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/local-search-indexes.md) is an independent restart optimization. Drain pending edits, check the [current store formats](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/current-runtime.md) and upgrade all typed TCP clients and hosts together.

For managed synchronization, pair with InterfaceDB.Transport.Repositories. See [account separation and offline edits](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/repository-access.md#what-reaches-the-device).

See the [integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/local-remote-repositories.md).

## Moving from source references

For compatibility this MIT package retains assembly `InterfaceDB.Commercial.Repositories.dll` and existing
namespaces, including `Idb.Commercial.Repositories`. Remove former source or DLL references when adopting the package so the same assembly loads only once.

Register implementations through dependency injection. Application services can keep using the repository and serializer interfaces.

## Versions and support

Use matching InterfaceDB package versions. [Preview.24 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/preview24-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/README.md)

InterfaceDB runs on managed .NET 10. The project plans future Rust engine work. Long-term C# support remains undecided, with no retirement date set.

[MIT license](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE) · [Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
