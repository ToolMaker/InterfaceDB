using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Implementation.Indexes;
using Idb.Libraries.Implementation.Serialization;
using MessagePack;

namespace Idb.Transport;

/// <summary>
/// Trusted, versioned mapping between application data and a permitted view/edit. Record ID and
/// revision are carried by the protocol. Never serialize a storage envelope, use type names from
/// the payload, or bind an unrestricted application model. Implementations must be thread-safe.
/// </summary>
public interface ITcpRecordProjection<T> where T : class, IStoredContract<T>
{
    string SchemaId { get; }
    byte[] EncodeView(T stored);
    T DecodeView(ReadOnlyMemory<byte> view);
    byte[] EncodeEdit(T edited);
    /// <summary>Apply only permitted fields to a detached server copy. Create a new entity for an insert.</summary>
    T ApplyEdit(T? copy, ReadOnlyMemory<byte> edit);
}

// The scalar mapper can write into the final view buffer with room for the protocol header.
// Custom projections continue to own and return only their field bytes.
internal interface IBufferedRecordProjection<in T>
{
    void WriteView(PooledByteBufferWriter buffer, T instance);
}

/// <summary>
/// Mandatory host-side authorization for a projected record. The authenticated scope and capability
/// checks have already succeeded. Reject by returning false. Never retain or publish these objects.
/// </summary>
public interface ITcpRecordWritePolicy<T> where T : class, IStoredContract<T>
{
    /// <summary>Current is null on insert. May set server-managed values on the candidate before approval.</summary>
    bool PrepareSave(DataAccessContext context, string recordId, T? current, T candidate);
    bool AllowDelete(DataAccessContext context, string recordId, T current);
}

/// <summary>
/// Immutable allowlist of scalar contract properties, in wire order. Only selected fields are read.
/// An edit has its own smaller schema. Use a fresh, detached instance for every factory invocation.
/// </summary>
public sealed class TcpRecordFields<T> : ITcpRecordProjection<T>, IBufferedRecordProjection<T>, ITcpSearchFields where T : class, IStoredContract<T>
{
    private readonly string _version;
    private readonly Func<T> _create;
    private readonly Type? _autoProperties;
    private readonly Field[] _view, _edit;
    private static readonly MessagePackSerializerOptions Options = MessagePackSerializerOptions.Standard
        .WithSecurity(MessagePackSecurity.UntrustedData);

    public TcpRecordFields(string version, Func<T> create) : this(version, create, []) { }

    /// <summary>Opt into indexing approved wire values without constructing a second host view.
    /// The sealed view must have ordinary auto-properties for every selected field.
    /// Supply the same view semantics at both ends and a side-effect-free detached factory.
    /// Projectors with custom accessors should use the regular constructor.</summary>
    public static TcpRecordFields<T> ForAutoProperties<TView>(string version, Func<TView> create)
        where TView : class, T
    {
        ArgumentNullException.ThrowIfNull(create);
        if (!typeof(TView).IsSealed)
            throw new ArgumentException("Direct view indexing requires a sealed implementation.", nameof(create));
        return new(version, create, [], typeof(TView));
    }

    private TcpRecordFields(string version, Func<T> create, Field[] fields, Type? autoProperties = null)
    {
        TransportValidation.ControlString(version, false);
        _autoProperties = autoProperties;
        _version = version;
        _create = create ?? throw new ArgumentNullException(nameof(create));
        _view = fields;
        _edit = fields.Where(f => f.Editable).ToArray();
        var schema = JsonSerializer.SerializeToUtf8Bytes(new object[] { "scalar-messagepack-v1", version,
            fields.Select(f => new object[] { f.Name, f.Type, f.Editable }).ToArray() });
        SchemaId = Convert.ToHexString(SHA256.HashData(schema));
    }

    public string SchemaId { get; }
    bool ITcpSearchFields.IsVisible(string name) => _view.Any(field => field.Name == name);

    /// <summary>Return this field on reads and accept edits subject to the server write policy.</summary>
    public TcpRecordFields<T> Editable<TValue>(Expression<Func<T, TValue>> property) => Add(property, true);

    /// <summary>Only the server may assign this field. The client property needs a setter to receive it.</summary>
    public TcpRecordFields<T> ReadOnly<TValue>(Expression<Func<T, TValue>> property) => Add(property, false);

    private TcpRecordFields<T> Add<TValue>(Expression<Func<T, TValue>> property, bool editable)
    {
        ArgumentNullException.ThrowIfNull(property);
        if (property.Body is not MemberExpression { Member: PropertyInfo p } member
            || member.Expression != property.Parameters.Single() || p.GetMethod is null || p.SetMethod is null
            || p.PropertyType != typeof(TValue) || p.GetIndexParameters().Length != 0 || p.Name == nameof(IStoredContract<T>.Envelope)
            || _view.Any(f => f.Name == p.Name) || _view.Length >= 256)
            throw new ArgumentException("Select a distinct, readable and writable scalar contract property.", nameof(property));
        var type = Nullable.GetUnderlyingType(typeof(TValue)) ?? typeof(TValue);
        if (!(type.IsEnum || type == typeof(string) || type == typeof(byte[]) || type == typeof(Guid)
            || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan)
            || type == typeof(decimal) || type == typeof(bool) || type == typeof(char)
            || type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(sbyte)
            || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort) || type == typeof(byte)
            || type == typeof(float) || type == typeof(double)))
            throw new ArgumentException("Use a dedicated projection for nested or non-scalar data.", nameof(property));
        if (_autoProperties is not null && !IsAutoProperty(_autoProperties, p))
            throw new ArgumentException("Direct view indexing requires auto-properties on the sealed implementation.", nameof(property));
        // Binding the interface accessors once also works without runtime code generation.
        return new(_version, _create, [.. _view, new Scalar<TValue>(p.Name, editable,
            p.GetMethod.CreateDelegate<Func<T, TValue>>(), p.SetMethod.CreateDelegate<Action<T, TValue>>())], _autoProperties);
    }

    private static bool IsAutoProperty(Type implementation, PropertyInfo property)
        => SearchIndexDiscovery.IsAutoAccessor(implementation, property.GetMethod!)
            && SearchIndexDiscovery.IsAutoAccessor(implementation, property.SetMethod!);

    Func<ReadOnlyMemory<byte>, object?[]>? ITcpSearchFields.BindScalarReader(IReadOnlyList<string> paths)
    {
        if (_autoProperties is null) return null;
        var fieldCount = paths.Count;
        var slots = new int[_view.Length];
        Array.Fill(slots, -1);
        for (var i = 0; i < paths.Count; i++)
        {
            var ordinal = Array.FindIndex(_view, field => field.Name == paths[i]);
            if (ordinal < 0 || slots[ordinal] != -1)
                throw new InvalidOperationException("A search field must occur once in the approved view.");
            slots[ordinal] = i;
        }
        return payload =>
        {
            var reader = new MessagePackReader(payload);
            if (!reader.TryReadArrayHeader(out var count) || count != _view.Length)
                throw new InvalidDataException("Unexpected record field count.");
            var values = new object?[fieldCount];
            // Decode even the unselected fields with the declared scalar codec,
            // so malformed input cannot pass validation by changing the query.
            for (var i = 0; i < slots.Length; i++)
                _view[i].ReadScalar(ref reader, slots[i], values);
            if (!reader.End) throw new InvalidDataException("Unexpected trailing record data.");
            return values;
        };
    }

    public byte[] EncodeView(T stored) => Encode(stored, _view);
    public T DecodeView(ReadOnlyMemory<byte> view) => Decode(_create(), view, _view);
    public byte[] EncodeEdit(T edited) => Encode(edited, _edit);
    public T ApplyEdit(T? copy, ReadOnlyMemory<byte> edit) => Decode(copy ?? _create(), edit, _edit);

    void IBufferedRecordProjection<T>.WriteView(PooledByteBufferWriter buffer, T instance)
        => Write(buffer, instance, _view);

    private static byte[] Encode(T instance, Field[] fields)
    {
        using var buffer = new PooledByteBufferWriter();
        Write(buffer, instance, fields);
        return buffer.WrittenSpan.ToArray();
    }

    private static void Write(PooledByteBufferWriter buffer, T instance, Field[] fields)
    {
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(fields.Length);
        foreach (var field in fields) field.Write(ref writer, instance);
        writer.Flush();
    }

    private static T Decode(T instance, ReadOnlyMemory<byte> payload, Field[] fields)
    {
        if (instance is null || instance.Envelope is not null)
            throw new InvalidOperationException("The record projection requires a detached entity.");
        var reader = new MessagePackReader(payload);
        if (!reader.TryReadArrayHeader(out var count) || count != fields.Length)
            throw new InvalidDataException("Unexpected record field count.");
        foreach (var field in fields) field.Read(ref reader, instance);
        if (!reader.End) throw new InvalidDataException("Unexpected trailing record data.");
        return instance;
    }

    private abstract class Field(string name, string type, bool editable)
    {
        internal string Name => name;
        internal string Type => type;
        internal bool Editable => editable;
        internal abstract void Write(ref MessagePackWriter writer, T item);
        internal abstract void Read(ref MessagePackReader reader, T item);
        internal abstract void ReadScalar(ref MessagePackReader reader, int slot, object?[] values);
    }

    private sealed class Scalar<TValue>(string name, bool editable, Func<T, TValue> get, Action<T, TValue> set)
        : Field(name, typeof(TValue).ToString(), editable)
    {
        internal override void Write(ref MessagePackWriter writer, T item)
            => MessagePackSerializer.Serialize(ref writer, get(item), Options);
        internal override void Read(ref MessagePackReader reader, T item)
            => set(item, MessagePackSerializer.Deserialize<TValue>(ref reader, Options));
        internal override void ReadScalar(ref MessagePackReader reader, int slot, object?[] values)
        {
            var value = MessagePackSerializer.Deserialize<TValue>(ref reader, Options);
            if (slot >= 0) values[slot] = value;
        }
    }
}
