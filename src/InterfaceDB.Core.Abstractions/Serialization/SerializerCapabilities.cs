// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using InterfaceDB.Contracts;

namespace InterfaceDB.Serialization;

/// <summary>A revision serializer that also enforces its payload limit on stream operations.</summary>
public interface IBoundedRevisionObjectSerializer<T> : IRevisionObjectSerializer<T> where T : class, IStoredContract<T>
{
    int MaximumPayloadBytes { get; }
}

/// <summary>Opt in to copying immutable scalar snapshots when materialization has no custom behavior.</summary>
public interface IScalarSnapshotPolicy
{
    bool CanCopyScalars(Type implementation);
}

/// <summary>Identifies ignored members for change notifications and conflict resolution.</summary>
public interface ISerializedMemberPolicy
{
    bool IsIgnored(MemberInfo member);
}

/// <summary>Encoding of a declared field before encryption. Implementations must never select a type from data.</summary>
public interface IFieldValueCodec
{
    byte[] Encode(Type declaredType, object? value);
    object? Decode(Type declaredType, ReadOnlyMemory<byte> payload);
    void Validate(Type declaredType, ReadOnlyMemory<byte> payload);
}

/// <summary>Optional field encoding selected with the envelope. All field operations must use the same encoding.</summary>
public interface IFieldValueCodecProvider
{
    IFieldValueCodec FieldValues { get; }
}
