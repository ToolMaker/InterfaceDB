# InterfaceDB.Transport.Repositories

> **Project direction.** This preview runs on managed .NET 10. We plan to move engine development to Rust.
> Long-term support for this C# repository is undecided. No retirement date has been set.
> See the [preview.23 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md).

Review [server-side search](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/tcp-repository.md#server-side-search) and [index persistence](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/local-search-indexes.md) separately from client-owned subscriptions and synchronization. Reconnect to refresh signed setups after a coordinated protected-record upgrade.

For protected records, upgrade synchronized clients and hosts together to [record protocol v2](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/tcp-record-access.md). Synchronize pending changes before upgrading.

Managed repositories can isolate device caches by account and approved dataset. Read the [upgrade steps](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/scoped-encryption.md#upgrade-an-existing-store) before changing key configuration.

Use matching `1.0.0-preview.23` versions across InterfaceDB packages.

TLS TCP adapters for InterfaceDB server-managed local/remote repositories and peer relay synchronization.

Part of [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), for .NET 10.
All implemented modules are free and MIT licensed. This is a preview release.

```sh
dotnet add package InterfaceDB.Transport.Repositories --version 1.0.0-preview.23
```

Use matching versions for all InterfaceDB packages. Configure implementations at the
composition root and consume repository/serializer abstractions in application code.

See the [integration guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/server-managed-setups.md)
and [upgrade notes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md).

For compatibility this package retains assembly `InterfaceDB.Commercial.Transport.dll` and existing
namespaces, including `Idb.Transport.Repositories`. A legacy `Commercial` name does not imply a paid feature
or a different license. Remove former source/DLL references when adopting the package;
do not load two implementations of the same assembly.

Object serialization is supplied through the existing DI abstractions. TCP carries the
configured object envelopes; package selection does not select a second object serializer.

## License and support

Licensed under MIT; the standard license is included. If InterfaceDB is useful to you,
please consider [sponsoring maintenance](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md).
Sponsorship is voluntary and adds no conditions to the license or feature access.
