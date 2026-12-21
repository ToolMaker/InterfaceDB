using System.Buffers.Binary;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Serialization;
using Idb.Transport.Repositories;

namespace Idb.Transport;

/// <summary>Public record identity within the authenticated store. Zero is an insert-only precondition.</summary>
public readonly record struct TcpRecordReference(string RecordId, long Revision);

/// <summary>Both ends must choose the same record projection. There is no fallback to opaque envelopes.</summary>
public static class TcpRecordProtocol
{
    private const string Prefix = "IDB-record-v1:";

    internal static bool IsRecordFormat(string? format) => format?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    internal static string Format(string storageFormat, string schemaId, bool synchronized = false)
    {
        TransportValidation.ControlString(storageFormat, false);
        if (IsRecordFormat(storageFormat) || string.IsNullOrWhiteSpace(schemaId) || schemaId.Length > 128
            || schemaId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("Specify a storage format and a stable record schema identifier.");
        var format = Prefix + (synchronized ? "sync:" : "direct:") + schemaId + ":" + storageFormat;
        TransportValidation.ControlString(format, false);
        return format;
    }

    /// <summary>Bind the host's storage serializer and trusted write rules to this entire alias.</summary>
    public static TcpStoreRegistration WithRecordAccess<T>(this TcpStoreRegistration registration,
        IDbContractConfigDto<T> contract, IRevisionObjectSerializer<T> serializer,
        ITcpRecordProjection<T> projection, ITcpRecordWritePolicy<T> writes,
        IRepositoryKeyResolver? scopedKeys = null)
        where T : class, IStoredContract<T>
        => BindHost(registration, contract, serializer, projection, writes, scopedKeys, null);

    internal static TcpStoreRegistration BindHost<T>(TcpStoreRegistration registration,
        IDbContractConfigDto<T> contract, IRevisionObjectSerializer<T> serializer,
        ITcpRecordProjection<T> projection, ITcpRecordWritePolicy<T> writes,
        IRepositoryKeyResolver? scopedKeys, ITcpRecordSync<T>? sync)
        where T : class, IStoredContract<T>
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentNullException.ThrowIfNull(writes);
        var format = Format(registration.Manifest.EnvelopeFormat, sync?.SchemaId ?? projection.SchemaId, sync is not null);
        if (StorageAccessPolicy.Find<T>() is not null) registration = registration.WithContract<T>();
        var manifest = registration.Manifest with { EnvelopeFormat = format };
        return registration with
        {
            Manifest = manifest,
            RecordEndpoint = new TcpRecordEndpoint<T>(registration.Alias, registration.Manifest, manifest,
                contract, serializer, projection, writes, scopedKeys, sync)
        };
    }

    /// <summary>Use only the approved record view and edit schema. Storage encryption belongs to the trusted host.</summary>
    public static TcpRepositoryOptions<T> WithRecordAccess<T>(this TcpRepositoryOptions<T> options,
        ITcpRecordProjection<T> projection) where T : class, IStoredContract<T>
        => BindClient(options, projection, null);

    internal static TcpRepositoryOptions<T> BindClient<T>(TcpRepositoryOptions<T> options,
        ITcpRecordProjection<T> projection, ITcpRecordSync<T>? sync) where T : class, IStoredContract<T>
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(projection);
        var connection = options.Connection;
        if (options.SerializerEnvelopeFormat != connection.Manifest.EnvelopeFormat)
            throw new ArgumentException("The storage manifest and serializer format must agree.");
        return options with
        {
            RecordProjection = projection, RecordSync = sync,
            Connection = connection with
            {
                Manifest = connection.Manifest with { EnvelopeFormat = Format(options.SerializerEnvelopeFormat, sync?.SchemaId ?? projection.SchemaId, sync is not null) }
            }
        };
    }

    // The surrounding record already carries the ID. The remainder after the fixed-width revision
    // is exactly one bounded application view, never the serialized storage envelope.
    internal static EncodedRecord View(TcpRecordReference reference, byte[] view, int maximum, RecordReceipt? receipt = null)
    {
        var prefix = HeaderSize(reference, maximum, receipt);
        if (view.Length > maximum - prefix) throw OversizedView();
        var result = new byte[prefix + view.Length];
        WriteHeader(result, reference.Revision, receipt);
        view.CopyTo(result, prefix);
        return new(reference.RecordId, result);
    }

    internal static EncodedRecord BufferedView<T>(TcpRecordReference reference, IBufferedRecordProjection<T> projection,
        T current, int maximum, RecordReceipt? receipt)
    {
        var prefix = HeaderSize(reference, maximum, receipt);
        using var buffer = new PooledByteBufferWriter();
        WriteHeader(buffer.GetSpan(prefix), reference.Revision, receipt);
        buffer.Advance(prefix);
        projection.WriteView(buffer, current);
        if (buffer.WrittenSpan.Length > maximum) throw OversizedView();
        return new(reference.RecordId, buffer.WrittenSpan.ToArray());
    }

    private static RemoteStoreException OversizedView()
        => new(RemoteErrorCode.LimitExceeded, "Record view exceeds the negotiated limit.");

    private static int HeaderSize(TcpRecordReference reference, int maximum, RecordReceipt? receipt)
    {
        int length = sizeof(long) + (receipt is null ? 0 : RecordReceipt.Size);
        if (reference.Revision <= 0 || maximum < length) throw OversizedView();
        return length;
    }

    private static void WriteHeader(Span<byte> buffer, long revision, RecordReceipt? receipt)
    {
        BinaryPrimitives.WriteInt64LittleEndian(buffer, revision);
        receipt?.WriteTo(buffer[sizeof(long)..]);
    }

    internal static TcpRecordReference Reference(string key, byte[] payload)
    {
        if (payload.Length < sizeof(long) || BinaryPrimitives.ReadInt64LittleEndian(payload) is not > 0
            || key == RepositoryRevisionStore.ClockKey || !ScopedEncodedStore.IsUnpartitioned(key))
            throw new InvalidDataException("Invalid transport record reference.");
        return new(key, BinaryPrimitives.ReadInt64LittleEndian(payload));
    }
}

// The optional delivery receipt is a part of the synchronization operation. No cache path,
// pending mutation queue, authorizing identity or arbitrary extension data crosses the wire.
internal readonly record struct RecordReceipt(Guid OperationId, bool Deleted)
{
    internal const int Size = 17;
    internal void WriteTo(Span<byte> bytes)
    {
        OperationId.TryWriteBytes(bytes);
        bytes[16] = Deleted ? (byte)1 : (byte)0;
    }

    internal byte[] Attach(byte[] data)
    {
        var bytes = new byte[checked(Size + data.Length)];
        WriteTo(bytes);
        data.CopyTo(bytes, Size);
        return bytes;
    }

    internal static RecordReceipt Read(ref ReadOnlyMemory<byte> data)
    {
        if (data.Length < Size || data.Span[16] > 1)
            throw new InvalidDataException("Invalid synchronization receipt.");
        var receipt = new RecordReceipt(new Guid(data.Span[..16]), data.Span[16] == 1);
        data = data[Size..];
        return receipt;
    }
}

internal interface ITcpRecordSync<T>
{
    string SchemaId { get; }
    RecordReceipt Read(byte[]? metadata);
    byte[] Write(RecordReceipt receipt);
    byte[] EncodeId(T item);
    T DecodeId(ReadOnlyMemory<byte> identity);
}

internal interface ITcpRecordEndpoint
{
    bool Synchronized { get; }
    CompatibilityManifest StorageManifest { get; }
    void Validate(TcpStoreRegistration registration, IDataAccessPolicy policy, TcpStoreHostOptions options);
    ITcpRecordSession Open(IRepositoryRevisionSession store, DataAccessScope scope, TransportLimits limits);
}

internal interface ITcpRecordSession
{
    ValueTask<EncodedStoreResponse> ReadAsync(EncodedStoreRequest request, CancellationToken token);
    ValueTask<PreparedRecordCommit> PrepareAsync(EncodedStoreRequest request, DataAccessContext context, CancellationToken token);
}

internal sealed record PreparedRecordCommit(EncodedStoreRequest Write, EncodedStoreResponse Reply);
