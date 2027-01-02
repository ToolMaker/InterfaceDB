// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Engine.Caching;

internal interface IScalarReadCopies<T> where T : class, IStoredContract<T>
{
    bool Supports(IObjectSerializer<T> serializer, T? instance);
    T? TryCopy(T decoded, IObjectEnvelope<T>? source = null);
}

// Opt-in only. Validate the actual implementation, including private fields, once
// per registration. An ineligible implementation never disables eligible peers.
internal sealed class ScalarReadCopies<T>(IReadOnlyList<Type> implementations, IScalarSnapshotPolicy? policy) : IScalarReadCopies<T>
    where T : class, IStoredContract<T>
{
    private readonly IScalarSnapshotPolicy? _policy = policy;
    private readonly HashSet<Type> _eligible = policy is null ? []
        : implementations.Where(t => CanCopy(t) && policy.CanCopyScalars(t)).ToHashSet();

    public bool Supports(IObjectSerializer<T> serializer, T? instance) =>
        ReferenceEquals(serializer, _policy) && instance is not null && _eligible.Contains(instance.GetType());

    public T? TryCopy(T decoded, IObjectEnvelope<T>? source = null)
    {
        if (!_eligible.Contains(decoded.GetType())) return null;
        // File readers may still be between deserialization and attachment.
        // Accept only the envelope that owns this newly decoded instance.
        var attached = decoded.Envelope;
        if (source is not null && (!ReferenceEquals(source.ObjectInstance, decoded) ||
            (attached is not null && !ReferenceEquals(attached, source)))) return null;
        if ((source ?? attached) is not IScalarEnvelopeCopy<T> shell ||
            shell.TryCopyShell() is not { } envelope) return null;

        var copy = EncryptedStorageFieldProcessor<T>.CloneForStorage(decoded);
        StoredContractEnvelopeAccessor<T>.SetEnvelope(copy, envelope);
        envelope.ObjectInstance = copy;
        return copy;
    }

    internal static bool CanCopy(Type type, bool copyByteArrays = false)
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        if (!type.IsSealed || type.BaseType != typeof(object)
            || type.GetMethods(members).Any(static method => method.Name == "Finalize")) return false;

        // Only conventional auto-properties. A custom or explicit Envelope accessor
        // could hand out another reference or invoke application logic on a copy.
        var properties = type.GetProperties(members);
        var fields = type.GetFields(members);
        if (!StoredContractChangeTracking.HasExpectedFields(type, fields, properties.Length) ||
            fields.Any(field => !StoredContractChangeTracking.IsGeneratedSlot(field) &&
                field.FieldType != typeof(IObjectEnvelope<T>) && !IsScalar(field.FieldType) &&
                !(copyByteArrays && field.FieldType == typeof(byte[]) && !field.IsInitOnly))) return false;
        bool hasEnvelope = false;
        foreach (var p in properties)
        {
            if (p.GetMethod?.IsDefined(typeof(CompilerGeneratedAttribute)) != true
                || p.SetMethod?.IsDefined(typeof(CompilerGeneratedAttribute)) != true
                || type.GetField($"<{p.Name}>k__BackingField", members) is not { } field
                || !field.IsDefined(typeof(CompilerGeneratedAttribute)) || field.FieldType != p.PropertyType) return false;
            if (p.Name == nameof(IStoredContract<T>.Envelope))
            {
                if (p.PropertyType != typeof(IObjectEnvelope<T>) || !p.GetMethod.IsPublic) return false;
                hasEnvelope = true;
            }
            else if (p.PropertyType == typeof(IObjectEnvelope<T>)) return false;
        }
        return hasEnvelope;
    }

    private static bool IsScalar(Type value)
    {
        var type = Nullable.GetUnderlyingType(value) ?? value;
        return type == typeof(string) || type.IsEnum || (type.IsPrimitive && type != typeof(IntPtr) && type != typeof(UIntPtr))
            || type == typeof(decimal) || type == typeof(Guid) || type == typeof(DateTime)
            || type == typeof(DateTimeOffset) || type == typeof(DateOnly) || type == typeof(TimeOnly) || type == typeof(TimeSpan);
    }
}
