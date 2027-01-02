// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Reflection;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories;

// Logical repositories own their identity and cannot be copied into a physical
// storage envelope. Only an implementation that can isolate its state opts in.
internal interface IWriteEnvelopeSnapshot<T> where T : class, IStoredContract<T>
{
    IObjectEnvelope<T> CopyForWrite(T entity);
}

/// <summary>
/// Captures sealed auto-property models with scalar values and optional byte arrays, without
/// a second serialization. Supply a stable application key for new records to order related
/// inserts. Otherwise all unassigned records share one ordering slot.
/// </summary>
public sealed class ScalarWriteSnapshotter<T>(Func<T, string>? applicationKey = null) : IWriteSnapshotter<T>
    where T : class, IStoredContract<T>
{
    private sealed record Layout(int BaseCharge, FieldInfo[] VariableFields);
    private readonly ConcurrentDictionary<Type, Layout> _layouts = new();

    private static Layout Inspect(Type type)
    {
        if (EncryptedStorageFieldProcessor<T>.RequiresEncryption ||
            !ScalarReadCopies<T>.CanCopy(type, copyByteArrays: true))
            throw new NotSupportedException("This model needs an explicit write snapshotter.");
        var fields = type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        return new(checked(512 + fields.Length * 32), fields.Where(static f =>
            f.FieldType == typeof(string) || f.FieldType == typeof(byte[])).ToArray());
    }

    public WriteSnapshot<T> Capture(T entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var layout = _layouts.GetOrAdd(entity.GetType(), static type => Inspect(type));
        var copy = EncryptedStorageFieldProcessor<T>.CloneForStorage(entity);
        long bytes = layout.BaseCharge;
        foreach (var field in layout.VariableFields)
        {
            switch (field.GetValue(copy))
            {
                case string text:
                    bytes += Charge(text);
                    break;
                case byte[] data:
                    bytes += data.LongLength;
                    field.SetValue(copy, data.ToArray());
                    break;
            }
        }

        if (entity.Envelope is { } original)
        {
            // Preserve the optimistic precondition but never share cache owners, weak
            // references, committed snapshots or the caller's mutable metadata.
            IObjectEnvelope<T> envelope;
            if (original is IWriteEnvelopeSnapshot<T> logical)
                envelope = logical.CopyForWrite(copy);
            else
            {
                if (original is not IScalarWriteEnvelope { SupportsScalarWriteSnapshot: true } ||
                    original is not IEncryptedFieldPresence { HasEncryptedFieldValues: false })
                    throw new NotSupportedException("This envelope needs an explicit write snapshotter.");
                envelope = EnvelopeWriteCoordinator<T>.CopyEnvelope(original);
                envelope.ObjectInstance = copy;
                EnvelopeWriteCoordinator<T>.CopyCondition(original, envelope);
            }
            StoredContractEnvelopeAccessor<T>.SetEnvelope(copy, envelope);
            bytes += Charge(envelope.EnvelopeCacheKey) + Charge(envelope.VersionTag) +
                Charge(envelope.ImplementationTypeName) + Charge(envelope.Location) +
                (envelope.ExtensionMetadata?.LongLength ?? 0);
        }
        var key = copy.Envelope?.EnvelopeCacheKey;
        if (string.IsNullOrWhiteSpace(key)) key = applicationKey?.Invoke(entity) ?? string.Empty;
        return new(copy, bytes + Charge(key), key);
    }

    private static long Charge(string? value) => 2L * (value?.Length ?? 0);
}
