# InterfaceDB.Storage.Atlas

Partition InterfaceDB records by key prefix across storage groups. Atlas supports durable writes, transactions and independent maintenance behind the typed repository.

[Choose storage](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/guide/storage.md) · [Migrate existing data](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/guide/migrate.md)

```powershell
dotnet add package InterfaceDB.Storage.Atlas --version 1.0.0-preview.23
```

Use the same [index declarations](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/indexes.md) as SegmentCore. Eligible stores can save a [local restart catalog](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/local-search-indexes.md). Control background writes with `SearchIndexWriteBehindInterval` or disable catalogs for memory-only indexing.

Atlas now runs independently of SegmentCore. If your code uses both providers, reference both packages explicitly.

Includes stricter backup and restore checks, optional record rollback protection and key migration. See [security maintenance](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/security-maintenance.md).

See the [integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/atlas-storage-provider.md).

## Moving from source references

For compatibility this MIT package retains assembly `InterfaceDB.Storage.AtlasCore.dll` and existing
namespaces, including `Idb.Storage.AtlasCore`. Remove former source or DLL references when adopting the package so the same assembly loads only once.

Register implementations through dependency injection. Application services can keep using the repository and serializer interfaces.

## Versions and support

Use matching InterfaceDB package versions. [Preview.23 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/README.md)

InterfaceDB runs on managed .NET 10. The project plans future Rust engine work. Long-term C# support remains undecided, with no retirement date set.

[MIT license](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE) · [Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
