# InterfaceDB.Core

Managed index, ordered read and revision services for InterfaceDB. This engine dependency includes the RadixForge text index integration.

Applications using the .NET repository API can continue to reference [InterfaceDB](https://www.nuget.org/packages/InterfaceDB). NuGet resolves this module automatically.

`ManagedPropertyIndexFactory` supplies [property indexes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/indexes.md), including RadixForge prefix and suffix paths. Choose modes independently of the in-memory row repository and restart policy.

Preview.24 requires RadixForge 1.2.0 or later. Update any direct version pin and rebuild the application.

See the [module guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/engine-modules.md) for dependency boundaries and integration details.

## Versions and support

Use matching InterfaceDB package versions. [Preview.24 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/preview24-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/README.md)

InterfaceDB runs on managed .NET 10. The project plans future Rust engine work. Long-term C# support remains undecided, with no retirement date set.

[MIT license](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE) · [Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
