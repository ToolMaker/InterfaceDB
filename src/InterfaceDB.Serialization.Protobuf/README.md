# InterfaceDB Protobuf serialization

> **Project direction.** This preview runs on managed .NET 10. We plan to move engine development to Rust.
> Long-term support for this C# repository is undecided. No retirement date has been set.
> See the [preview.23 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md).

Keep the [frozen type mapping](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/protobuf-serialization.md) consistent on both ends of [server-side search](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/tcp-repository.md#server-side-search). The contract declares [index modes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/indexes.md) independently of the codec.

This optional MIT package implements `IRevisionObjectSerializer<T>` using
[protobuf-net](https://github.com/protobuf-net/protobuf-net) under Apache-2.0.
It preserves InterfaceDB identity, contract version, revisions, encrypted fields
and extension metadata in a Protobuf envelope. Register it by database key for
File, SegmentCore, Atlas or the TLS TCP connector.

For [scoped encryption and key migration](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/scoped-encryption.md) over TCP, supply the plain Protobuf serializer. The adapter applies encryption once.

```powershell
dotnet add package InterfaceDB.Serialization.Protobuf --version 1.0.0-preview.23
```

Use matching InterfaceDB package versions. The package ships
`schemas/envelope.proto`. HTTP/2 gRPC hosting is separate work.
See the [registration and migration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/protobuf-serialization.md)
and [preview.23 release notes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md).
