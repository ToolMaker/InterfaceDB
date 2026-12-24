# InterfaceDB.Storage.Abstractions

> **Project direction.** This preview runs on managed .NET 10. We plan to move engine development to Rust.
> Long-term support for this C# repository is undecided. No retirement date has been set.
> See the [preview.23 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md).

`IIndexRepositoryFactory` creates private resident row repositories. Respect ordinal physical keys, immutable replacements and concurrent readers. See the [registration and lifetime rules](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/indexes.md#replace-one-part-at-a-time-with-di).

Storage capabilities for record access, atomic writes and durable file operations.

Applications using the .NET repository API can continue to reference [InterfaceDB](https://www.nuget.org/packages/InterfaceDB). NuGet resolves this module automatically.

See the [module guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/engine-modules.md) for dependency boundaries and integration details. MIT licensed.
