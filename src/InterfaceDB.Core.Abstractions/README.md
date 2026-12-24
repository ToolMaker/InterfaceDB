# InterfaceDB.Core.Abstractions

> **Project direction.** This preview runs on managed .NET 10. We plan to move engine development to Rust.
> Long-term support for this C# repository is undecided. No retirement date has been set.
> See the [preview.23 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md).

Implement `IPropertyIndexFactory` to provide a fresh lookup index for each property. A declined lookup and an empty set have different meanings. See [factory contracts and keyed registration](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/indexes.md#replace-one-part-at-a-time-with-di).

Contracts for scalar indexes, comparison operators and range queries independent of repository discovery.

Applications using the .NET repository API can continue to reference [InterfaceDB](https://www.nuget.org/packages/InterfaceDB). NuGet resolves this module automatically.

See the [module guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/engine-modules.md) for dependency boundaries and integration details. MIT licensed.
