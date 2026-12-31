# InterfaceDB.Core.Abstractions

Define scalar indexes, range queries and envelope serializers without a dependency on a repository, storage engine or serialization library.

This package contains the stored contract, envelope and serializer interfaces. Use `IRevisionObjectSerializer<T>` for writable repositories and implement only the additional capabilities your format supports. See the [serializer guide](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/serializer-configuration.md).

Applications using the .NET repository API can continue to reference [InterfaceDB](https://www.nuget.org/packages/InterfaceDB). NuGet resolves this module automatically.

Implement `IPropertyIndexFactory` to provide a fresh lookup index for each property. A declined lookup and an empty set have different meanings. See [factory contracts and keyed registration](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/indexes.md#replace-one-part-at-a-time-with-di).

See the [module guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/engine-modules.md) for dependency boundaries and integration details.

## Versions and support

Use matching InterfaceDB package versions. [Preview.24 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/preview24-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/README.md)

InterfaceDB runs on managed .NET 10. The project plans future Rust engine work. Long-term C# support remains undecided, with no retirement date set.

[MIT license](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE) · [Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
