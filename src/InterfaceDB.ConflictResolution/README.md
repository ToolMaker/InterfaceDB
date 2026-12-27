# InterfaceDB.ConflictResolution

Resolve conflicting edits with a three-way merge using the retained original, the latest saved record and the user’s changes.

[Edit an order](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/guide/orders.md) · [Retained editing](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/retained-editing.md)

```powershell
dotnet add package InterfaceDB.ConflictResolution --version 1.0.0-preview.24
```

Enable retained editing before starting a merge. Strict revision checks remain the default. Your application decides how to handle a conflict left unresolved by a strategy.

See the [integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/conflict-resolution.md).

## Moving from source references

For compatibility this MIT package retains assembly `InterfaceDB.Commercial.ConflictResolution.dll` and existing
namespaces, including `Idb.Commercial.ConflictResolution`. Remove former source or DLL references when adopting the package so the same assembly loads only once.

Register implementations through dependency injection. Application services can keep using the repository and serializer interfaces.

## Versions and support

Use matching InterfaceDB package versions. [Preview.24 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/preview24-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/README.md)

InterfaceDB runs on managed .NET 10. The project plans future Rust engine work. Long-term C# support remains undecided, with no retirement date set.

[MIT license](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE) · [Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
