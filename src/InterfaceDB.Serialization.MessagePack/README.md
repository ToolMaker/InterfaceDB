<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.Serialization.MessagePack

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

```powershell
dotnet add package InterfaceDB.Serialization.MessagePack --version 1.0.0-preview.25
```

This is the default serializer for InterfaceDB. Installing the main package brings
it in automatically. Use a matching set of InterfaceDB packages.

Preview.25 uses MessagePack 4.1.2. Rebuild any custom formatters for the
new API. See the [upgrade and schema notes](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/serializer-configuration.md#upgrading-messagepack)
before opening an existing store.

`BinaryObjectSerializer<TContract>` reads and writes IDB6 envelopes, including the
storage key, revision, encrypted fields and extension metadata. Use the keyed
`IObjectSerializer<TContract>` registration to select a provider for a repository.
`BinaryValueSerializer<T>` handles standalone values without a record envelope.

This package also owns the existing binary encodings for TCP values and sync
metadata. Switching an envelope serializer leaves those formats intact. See the
[serializer guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/serializer-configuration.md).

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Choose packages](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/engine-modules.md#what-to-install)
