# InterfaceDB.Storage.File

> **Project direction.** This preview runs on managed .NET 10. We plan to move engine development to Rust.
> Long-term support for this C# repository is undecided. No retirement date has been set.
> See the [preview.23 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md).

File repositories can use [in-memory property indexes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/indexes.md). They rebuild from records. The optional embedded restart catalog applies to eligible SegmentCore and Atlas stores.

File publication, durable writes and bounded reads for InterfaceDB storage providers.

Applications using the .NET repository API can continue to reference [InterfaceDB](https://www.nuget.org/packages/InterfaceDB). NuGet resolves this module automatically.

See the [module guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/engine-modules.md) for dependency boundaries and integration details. MIT licensed.
