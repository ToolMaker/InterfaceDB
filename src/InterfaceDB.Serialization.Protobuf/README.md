# InterfaceDB.Serialization.Protobuf

Use Protobuf to serialize InterfaceDB envelopes while retaining record revisions. Supports compatible embedded and TCP stores. Includes an envelope schema.

```powershell
dotnet add package InterfaceDB.Serialization.Protobuf --version 1.0.0-preview.24
```

This optional MIT package implements `IRevisionObjectSerializer<T>` using
[protobuf-net](https://github.com/protobuf-net/protobuf-net) under Apache-2.0.
It preserves InterfaceDB identity, contract version, revisions, encrypted fields
and extension metadata in a Protobuf envelope. Register it by database key for
File, SegmentCore, Atlas or the TLS TCP connector.

For [scoped encryption and key migration](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/scoped-encryption.md) over TCP, supply the plain Protobuf serializer. The adapter applies encryption once.

Keep the [frozen type mapping](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/protobuf-serialization.md) consistent on both ends of [server-side search](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/tcp-repository.md#server-side-search). The contract declares [index modes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/indexes.md) independently of the codec.

Use matching InterfaceDB package versions. The package ships
`schemas/envelope.proto`. HTTP/2 gRPC hosting is separate work.

[Registration and migration](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/protobuf-serialization.md)

## Versions and support

Use matching InterfaceDB package versions. [Preview.24 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/preview24-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/README.md)

InterfaceDB runs on managed .NET 10. The project plans future Rust engine work. Long-term C# support remains undecided, with no retirement date set.

[MIT license](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE) · [Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)

In source after preview.24, declare ordinary fields at registration with
`new ProtobufSchema<IOrder>().Map<Order>("order-v1", (1, nameof(Order.Id))).Build()`.
Map every persisted field and keep its number and type ID stable. Use the advanced
model constructor for nested messages and inheritance. Register the result as
the keyed `IObjectSerializer<IOrder>` before adding the repository. The standalone
provider depends on the shared contracts and protobuf-net.
