// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using global::ProtoBuf;
namespace InterfaceDB.Serialization.Protobuf;

// Persistent field numbers must never be reused or renumbered.
[ProtoContract]
internal struct EnvelopeMessage
{
    public EnvelopeMessage() { }

    [ProtoMember(1)] public int FormatVersion { get; set; }
    [ProtoMember(2)] public string Key { get; set; } = "";
    [ProtoMember(3)] public string ContractVersion { get; set; } = "";
    [ProtoMember(4)] public long Revision { get; set; }
    [ProtoMember(5)] public string TypeId { get; set; } = "";
    [ProtoMember(6)] public bool CacheObject { get; set; }
    [ProtoMember(7, OverwriteList = false)] public ReadOnlyMemory<byte> Payload { get; set; }
    [ProtoMember(8)] public List<EncryptedFieldMessage>? EncryptedFields { get; set; }
    [ProtoMember(9)] public bool HasExtensionMetadata { get; set; }
    [ProtoMember(10, OverwriteList = false)] public byte[] ExtensionMetadata { get; set; } = [];
}

[ProtoContract]
internal sealed class EncryptedFieldMessage
{
    [ProtoMember(1)] public string Name { get; set; } = "";
    [ProtoMember(2)] public string ProfileName { get; set; } = "";
    [ProtoMember(3)] public string PropertyTypeName { get; set; } = "";
    [ProtoMember(4, OverwriteList = false)] public byte[] Ciphertext { get; set; } = [];
}
