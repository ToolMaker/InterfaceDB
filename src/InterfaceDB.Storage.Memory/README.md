# InterfaceDB.Storage.Memory

In-memory records, index rows and capacity tracking for InterfaceDB. Register memory repositories through the main InterfaceDB package.

NuGet restores this dependency automatically when you install [InterfaceDB](https://www.nuget.org/packages/InterfaceDB).

`ResidentStoreFactory` supplies a private [index row repository](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/indexes.md#replace-one-part-at-a-time-with-di). For application objects, see [Memory snapshot reuse and backing delivery](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/memory-repository.md). These options are configured separately.

See the [module guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/engine-modules.md) for dependency boundaries and integration details.

## Versions and support

Use matching InterfaceDB package versions. [Preview.23 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/README.md)

InterfaceDB runs on managed .NET 10. The project plans future Rust engine work. Long-term C# support remains undecided, with no retirement date set.

[MIT license](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE) · [Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
