using System.Buffers;
using Idb.Libraries.Implementation.Serialization;
using MessagePack;

namespace Idb.Transport;

/// <summary>Private MessagePack scalar stream for authenticated local checkpoints.
/// The schema supplies the exact types. Never load application types from disk.</summary>
internal static class TcpCheckpointScalars
{
    private static readonly MessagePackSerializerOptions Options = MessagePackSerializerOptions.Standard
        .WithSecurity(MessagePackSecurity.UntrustedData);

    internal static void Write(ref MessagePackWriter writer, ReadOnlySpan<object?> values)
    {
        foreach (var value in values)
        {
            switch (value)
            {
                case null: writer.WriteNil(); break;
                case string text: WriteText(ref writer, text); break;
                case int n: writer.Write(n); break;
                case bool b: writer.Write(b); break;
                case long n: writer.Write(n); break;
                case uint n: writer.Write(n); break;
                case ulong n: writer.Write(n); break;
                case byte n: writer.Write(n); break;
                case sbyte n: writer.Write(n); break;
                case short n: writer.Write(n); break;
                case ushort n: writer.Write(n); break;
                case char c: writer.Write((ushort)c); break;
                case float n: writer.Write(n); break;
                case double n: writer.Write(n); break;
                case TimeSpan duration: writer.Write(duration.Ticks); break;
                case DateTime date: writer.Write(date.Ticks); writer.Write((byte)date.Kind); break;
                case DateTimeOffset date: writer.Write(date.Ticks); writer.Write(date.Offset.Ticks); break;
                case decimal n: MessagePackSerializer.Serialize(ref writer, n, Options); break;
                case Guid id: MessagePackSerializer.Serialize(ref writer, id, Options); break;
                default: throw new InvalidDataException("Unsupported search checkpoint scalar.");
            }
        }
    }

    internal static void WriteText(ref MessagePackWriter writer, string text)
    {
        // Reject invalid UTF-16 instead of silently substituting a different search key.
        _ = TcpSearchProtocol.Utf8.GetByteCount(text);
        writer.Write(text);
    }

    internal static object?[] Read(ref MessagePackReader reader, IReadOnlyList<Type> types)
    {
        var values = new object?[types.Count];
        for (var i = 0; i < values.Length; i++)
            if (!reader.TryReadNil()) values[i] = ReadValue(ref reader, types[i]);
        return values;
    }

    private static object ReadValue(ref MessagePackReader reader, Type type)
    {
        if (type == typeof(string)) return reader.ReadString()!;
        if (type == typeof(int)) return reader.ReadInt32();
        if (type == typeof(bool)) return reader.ReadBoolean();
        if (type == typeof(long)) return reader.ReadInt64();
        if (type == typeof(uint)) return reader.ReadUInt32();
        if (type == typeof(ulong)) return reader.ReadUInt64();
        if (type == typeof(byte)) return reader.ReadByte();
        if (type == typeof(sbyte)) return reader.ReadSByte();
        if (type == typeof(short)) return reader.ReadInt16();
        if (type == typeof(ushort)) return reader.ReadUInt16();
        if (type == typeof(char)) return (char)reader.ReadUInt16();
        if (type == typeof(float)) return reader.ReadSingle();
        if (type == typeof(double)) return reader.ReadDouble();
        if (type == typeof(TimeSpan)) return TimeSpan.FromTicks(reader.ReadInt64());
        if (type == typeof(DateTime)) return new DateTime(reader.ReadInt64(), (DateTimeKind)reader.ReadByte());
        if (type == typeof(DateTimeOffset)) return new DateTimeOffset(reader.ReadInt64(), TimeSpan.FromTicks(reader.ReadInt64()));
        if (type == typeof(decimal)) return MessagePackSerializer.Deserialize<decimal>(ref reader, Options);
        if (type == typeof(Guid)) return MessagePackSerializer.Deserialize<Guid>(ref reader, Options);
        throw new InvalidDataException("Unsupported search checkpoint schema.");
    }
}

/// <summary>Bounded plaintext staging. The underlying pool clears every returned buffer.</summary>
internal sealed class CheckpointBuffer(int maximumBytes) : IBufferWriter<byte>, IDisposable
{
    private readonly PooledByteBufferWriter _buffer = new(Math.Min(maximumBytes, 65536));
    internal ReadOnlySpan<byte> Written => _buffer.WrittenSpan;
    private int Remaining => maximumBytes - _buffer.WrittenCount;

    public void Advance(int count)
    {
        Check(count);
        _buffer.Advance(count);
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Check(Math.Max(1, sizeHint));
        var memory = _buffer.GetMemory(sizeHint);
        return memory[..Math.Min(memory.Length, Remaining)];
    }

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
    public void Dispose() => _buffer.Dispose();

    private void Check(int count)
    {
        if ((uint)count > (uint)Remaining) throw new InvalidDataException("Search checkpoint too large.");
    }
}
