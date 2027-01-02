<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.Serialization.Protobuf

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

**Preview.25**

Use the dedicated Protobuf provider with the updated serializer contracts. Review the allowed runtime types and test existing data on a copy.

The bundled `schemas/envelope.proto` schema remains available under MIT.

Use Protobuf to serialize InterfaceDB envelopes while retaining record revisions. Supports compatible embedded and TCP stores. Includes an envelope schema.

```powershell
dotnet add package InterfaceDB.Serialization.Protobuf --version 1.0.0-preview.25
```

This optional package implements `IRevisionObjectSerializer<T>` using
[protobuf-net](https://github.com/protobuf-net/protobuf-net) under Apache-2.0.
It preserves InterfaceDB identity, contract version, revisions, encrypted fields
and extension metadata in a Protobuf envelope. Register it by database key for
File, SegmentCore, Atlas or the TLS TCP connector.

For [scoped encryption and key migration](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/scoped-encryption.md) over TCP, supply the plain Protobuf serializer. The adapter applies encryption once.

Keep the [frozen type mapping](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/protobuf-serialization.md) consistent on both ends of [server-side search](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/tcp-repository.md#server-side-search). The contract declares [index modes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/indexes.md) independently of the codec.

Use matching InterfaceDB package versions. The package ships
`schemas/envelope.proto`. HTTP/2 gRPC hosting is separate work.

[Registration and migration](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/protobuf-serialization.md)

## Versions and support

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/README.md)

InterfaceDB runs on managed .NET 10.

[Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)

In preview.25, declare ordinary fields at registration with
`new ProtobufSchema<IOrder>().Map<Order>("order-v1", (1, nameof(Order.Id))).Build()`.
Map every persisted field and keep its number and type ID stable. Use the advanced
model constructor for nested messages and inheritance. Register the result as
the keyed `IObjectSerializer<IOrder>` before adding the repository. The standalone
provider depends on the shared contracts and protobuf-net.
