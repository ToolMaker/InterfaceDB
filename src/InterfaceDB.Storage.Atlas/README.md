# InterfaceDB.Storage.Atlas

## Preview.20

Includes stricter backup and restore checks, optional record rollback protection and key migration. See [security maintenance](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.20/documentation/security-maintenance.md).

Use matching `1.0.0-preview.20` versions across InterfaceDB packages. See the
[release and upgrade notes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.20/documentation/preview20-release-notes.md).

Prefix-partitioned Atlas hybrid storage provider for InterfaceDB, with durable writes, transactions and independent maintenance.

Part of [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), for .NET 10.
All implemented modules are free and MIT licensed. This is a preview release.

```sh
dotnet add package InterfaceDB.Storage.Atlas --version 1.0.0-preview.20
```

Use matching versions for all InterfaceDB packages. Configure implementations at the
composition root and consume repository/serializer abstractions in application code.

See the [integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.17/documentation/atlas-storage-provider.md)
and [upgrade notes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.17/documentation/preview17-release-notes.md).

For compatibility this package retains assembly `InterfaceDB.Storage.AtlasCore.dll` and existing
namespaces, including `Idb.Storage.AtlasCore`. A legacy `Commercial` name does not imply a paid feature
or a different license. Remove former source/DLL references when adopting the package;
do not load two implementations of the same assembly.

Object serialization is supplied through the existing DI abstractions. TCP carries the
configured object envelopes; package selection does not select a second object serializer.

## License and support

Licensed under MIT; the standard license is included. If InterfaceDB is useful to you,
please consider [sponsoring maintenance](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md).
Sponsorship is voluntary and adds no conditions to the license or feature access.
