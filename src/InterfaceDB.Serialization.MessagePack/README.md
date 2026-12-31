# InterfaceDB.Serialization.MessagePack

This is the default serializer for InterfaceDB. Installing the main package brings
it in automatically. Use a matching set of InterfaceDB packages.

`BinaryObjectSerializer<TContract>` reads and writes IDB6 envelopes, including the
storage key, revision, encrypted fields and extension metadata. Use the keyed
`IObjectSerializer<TContract>` registration to select a provider for a repository.
`BinaryValueSerializer<T>` handles standalone values without a record envelope.

This package also owns the existing binary encodings for TCP values and sync
metadata. Switching an envelope serializer leaves those formats intact. See the
[serializer guide](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/serializer-configuration.md).
