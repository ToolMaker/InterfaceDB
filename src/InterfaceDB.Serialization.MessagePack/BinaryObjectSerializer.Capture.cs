using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using global::MessagePack;

namespace InterfaceDB.Serialization.MessagePack;

public sealed partial class BinaryObjectSerializer<TContract> : IScalarEnvelopeWriterFactory<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private delegate void CaptureScalars(ref MessagePackWriter writer, object instance, object?[] values);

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
        var writer = Expression.Parameter(typeof(MessagePackWriter).MakeByRefType(), "writer");
        var instance = Expression.Parameter(typeof(object), "instance");
        var values = Expression.Parameter(typeof(object[]), "values");
        var row = Expression.Variable(type, "row");
        var locals = new List<ParameterExpression> { row };
        var body = new List<Expression>
        {
            Expression.Assign(row, Expression.Convert(instance, type)),
            Expression.Call(writer, nameof(MessagePackWriter.WriteMapHeader), null, Expression.Constant(fields.Length))
        };
        foreach (var (member, slot) in fields)
        {
            var value = Expression.Variable(member.PropertyType, member.Name);
            var key = MessagePackSerializer.Serialize(member.Name, MessagePackSerializerOptions.Standard);
            locals.Add(value);
            body.Add(Expression.Call(typeof(BinaryObjectSerializer<TContract>), nameof(WriteKey), null,
                writer, Expression.Constant(key)));
            body.Add(Expression.Assign(value, Expression.Property(row, member)));
            body.Add(Expression.Call(writer, typeof(MessagePackWriter).GetMethod(nameof(MessagePackWriter.Write), [member.PropertyType])!, value));
            if (slot >= 0)
                body.Add(Expression.Assign(Expression.ArrayAccess(values, Expression.Constant(slot)), Expression.Convert(value, typeof(object))));
        }
        body.Add(Expression.Empty());
        return Expression.Lambda<CaptureScalars>(Expression.Block(locals, body), writer, instance, values).Compile();
    }

    private static void WriteKey(ref MessagePackWriter writer, byte[] key) => writer.WriteRaw(key);
}
