// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using global::MessagePack;
using SerializerFoundation;

namespace InterfaceDB.Serialization.MessagePack;

public sealed partial class BinaryObjectSerializer<TContract> : IScalarEnvelopeWriterFactory<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private delegate void CaptureScalars(ref BufferWriterWriteBuffer writer, object instance, object?[] values);

    IScalarEnvelopeWriter<TContract>? IScalarEnvelopeWriterFactory<TContract>.BindScalarWriter(IReadOnlyList<string> properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        if (properties.Count == 0 || !RuntimeFeature.IsDynamicCodeCompiled) return null;
        var writers = ScalarLayouts(properties).ToDictionary(shape => shape.Type,
            shape => CompileWriter(shape.Type, shape.Fields));
        return writers.Count == 0 ? null : new ScalarWriter(this, writers, properties.Count);
    }

    private sealed class ScalarWriter(BinaryObjectSerializer<TContract> owner, Dictionary<Type, CaptureScalars> writers,
        int count) : IScalarEnvelopeWriter<TContract>
    {
        public bool TrySerialize(IObjectEnvelope<TContract> envelope, [NotNullWhen(true)] out byte[]? payload,
            [NotNullWhen(true)] out object?[]? values)
        {
            ArgumentNullException.ThrowIfNull(envelope);
            if (envelope is not IEncryptedFieldPresence { HasEncryptedFieldValues: false } ||
                envelope.ObjectInstance is not { } item || !writers.TryGetValue(item.GetType(), out var writer))
            {
                payload = null;
                values = null;
                return false;
            }
            values = new object?[count];
            payload = owner.SerializeCore(envelope, canonical: false, writer, values);
            return true;
        }
    }

    // Compile once for each enrolled plain shape. The contract's index order is
    // independent of the MessagePack map order. A typed local feeds both consumers.
    private static CaptureScalars CompileWriter(Type type, ScalarPropertyMap<TContract>.Field[] fields)
    {
        var writer = Expression.Parameter(typeof(BufferWriterWriteBuffer).MakeByRefType(), "writer");
        var instance = Expression.Parameter(typeof(object), "instance");
        var values = Expression.Parameter(typeof(object[]), "values");
        var row = Expression.Variable(type, "row");
        var locals = new List<ParameterExpression> { row };
        var body = new List<Expression>
        {
            Expression.Assign(row, Expression.Convert(instance, type)),
            Expression.Call(typeof(BinaryObjectSerializer<TContract>), nameof(WriteMapHeader), null, writer, Expression.Constant(fields.Length))
        };
        foreach (var (member, slot) in fields)
        {
            var value = Expression.Variable(member.PropertyType, member.Name);
            var key = MessagePackSerializer.Serialize(member.Name, MessagePackSerializerOptions.Default);
            locals.Add(value);
            body.Add(Expression.Call(typeof(BinaryObjectSerializer<TContract>), nameof(WriteKey), null,
                writer, Expression.Constant(key)));
            body.Add(Expression.Assign(value, Expression.Property(row, member)));
            body.Add(Expression.Call(typeof(BinaryObjectSerializer<TContract>), nameof(WriteScalar), null, writer, value));
            if (slot >= 0)
                body.Add(Expression.Assign(Expression.ArrayAccess(values, Expression.Constant(slot)), Expression.Convert(value, typeof(object))));
        }
        body.Add(Expression.Empty());
        return Expression.Lambda<CaptureScalars>(Expression.Block(locals, body), writer, instance, values).Compile();
    }

    private static void WriteMapHeader(ref BufferWriterWriteBuffer writer, int count) => writer.WriteMapHeader(count);
    private static void WriteScalar(ref BufferWriterWriteBuffer writer, int value) => writer.WriteInt32(value);
    private static void WriteScalar(ref BufferWriterWriteBuffer writer, long value) => writer.WriteInt64(value);
    private static void WriteScalar(ref BufferWriterWriteBuffer writer, bool value) => writer.WriteBoolean(value);
    private static void WriteScalar(ref BufferWriterWriteBuffer writer, string? value) => writer.WriteString(value);
    private static void WriteScalar(ref BufferWriterWriteBuffer writer, byte[]? value)
    {
        if (value is null) writer.WriteNil();
        else writer.WriteBinary(value);
    }

    private static void WriteKey(ref BufferWriterWriteBuffer writer, byte[] key) => writer.WriteRaw(key);
}
