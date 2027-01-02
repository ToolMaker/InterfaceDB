<!--
Copyright (c) 2026 Ernie Gunning.

Licensed under the MIT License.
See LICENSES/MIT.txt in the project root for license terms.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.Storage.Abstractions

[InterfaceDB](https://github.com/ToolMaker/InterfaceDB) was originally developed by Ernie Gunning.

**License.** This contract package uses the [MIT license](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSES/MIT.txt). The database and server have [separate terms](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

**Preview.25**

Review storage capabilities for acknowledgements and explicit flushes. Rebuild custom providers for the updated InterfaceDB storage namespaces.

Contracts for InterfaceDB storage implementations, including record access, atomic writes, index rows and durable file operations. Restored with InterfaceDB.

Applications using the .NET repository API can continue to reference [InterfaceDB](https://www.nuget.org/packages/InterfaceDB). NuGet resolves this module automatically.

`IIndexRepositoryFactory` creates private resident row repositories. Respect ordinal physical keys, immutable replacements and concurrent readers. See the [registration and lifetime rules](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/indexes.md#replace-one-part-at-a-time-with-di).

See the [module guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/engine-modules.md) for dependency boundaries and integration details.

## Versions and support

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/README.md)

InterfaceDB runs on managed .NET 10.

[Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
