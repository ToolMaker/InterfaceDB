<!--
Copyright (c) 2026 Ernie Gunning.

Licensed under the MIT License.
See LICENSES/MIT.txt in the project root for license terms.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.Core.Abstractions

[InterfaceDB](https://github.com/ToolMaker/InterfaceDB) was originally developed by Ernie Gunning.

**License.** This contract package uses the [MIT license](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSES/MIT.txt). The database and server have [separate terms](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

**Preview.25**

Rebuild custom index and serializer providers against the shared contracts in the InterfaceDB namespaces.

Define scalar indexes, range queries and envelope serializers without a dependency on a repository, storage engine or serialization library.

This package contains the stored contract, envelope and serializer interfaces. Use `IRevisionObjectSerializer<T>` for writable repositories and implement only the additional capabilities your format supports. See the [serializer guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/serializer-configuration.md).

Implement `IIndexStatistics` to advise the query planner on the overlap between two indexed filters. Existing scalar index providers need no changes. See [query planning](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/query-planning.md#estimating-how-many-records-match-both-filters).

Applications using the .NET repository API can continue to reference [InterfaceDB](https://www.nuget.org/packages/InterfaceDB). NuGet resolves this module automatically.

Implement `IPropertyIndexFactory` to provide a fresh lookup index for each property. A declined lookup and an empty set have different meanings. See [factory contracts and keyed registration](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/indexes.md#replace-one-part-at-a-time-with-di).

See the [module guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/engine-modules.md) for dependency boundaries and integration details.

## Versions and support

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/README.md)

InterfaceDB runs on managed .NET 10.

[Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
