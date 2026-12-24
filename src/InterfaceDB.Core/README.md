# InterfaceDB.Core

> **Project direction.** This preview runs on managed .NET 10. We plan to move engine development to Rust.
> Long-term support for this C# repository is undecided. No retirement date has been set.
> See the [preview.23 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md).

`ManagedPropertyIndexFactory` supplies [property indexes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/indexes.md), including RadixForge prefix and suffix paths. Choose modes independently of the in-memory row repository and restart policy.

Managed indexes, ordered reads and revision coordination for InterfaceDB. Preview.23 requires RadixForge 1.2.0 or later. Update any direct version pin and rebuild your application.

Applications using the .NET repository API can continue to reference [InterfaceDB](https://www.nuget.org/packages/InterfaceDB). NuGet resolves this module automatically.

See the [module guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/engine-modules.md) for dependency boundaries and integration details. MIT licensed.
