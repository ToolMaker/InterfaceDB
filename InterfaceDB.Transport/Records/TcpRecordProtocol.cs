using System.Buffers.Binary;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Serialization;
using Idb.Transport.Repositories;

namespace Idb.Transport;

/// <summary>Public record identity within the authenticated store. Zero is an insert-only precondition.</summary>
public readonly record struct TcpRecordReference(string RecordId, long Revision) : IEnvelopeIdentity
{
    public string RecordId { get; } = RecordId;
    public long Revision { get; } = Revision;
}

/// <summary>Both ends must choose the same record projection. There is no fallback to opaque envelopes.</summary>
public static class TcpRecordProtocol
{
    private const string LegacyPrefix = "IDB-record-v1:";
    private const string Prefix = "IDB-record-v2:";
    internal const int HeaderBytes = sizeof(long) + TcpRecordProofs.Size;

    internal static bool IsRecordFormat(string? format) => format is not null
        && (format.StartsWith(Prefix, StringComparison.Ordinal) || format.StartsWith(LegacyPrefix, StringComparison.Ordinal));

    // V2 adds a wire-only proof. Keep existing device data, authorization partitions and pending
    // synchronization queues under their original identity. Always negotiate the full V2 manifest.
    internal static string CacheFormat(string format) => format.StartsWith(Prefix, StringComparison.Ordinal)
        ? LegacyPrefix + format[Prefix.Length..] : format;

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
                contract, serializer, projection, writes,
                new TcpRecordStorageFactory<T>(registration.Alias, manifest, contract, serializer, scopedKeys), sync)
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

    // The ID is already the record key. Write the revision and proof directly into the
    // output buffer, followed by the optional sync receipt and one application view.
    internal static EncodedRecord View<TIdentity>(TIdentity reference, ITcpRecordProofs? proofs, byte[] view,
        int maximum, RecordReceipt? receipt = null) where TIdentity : IEnvelopeIdentity
    {
        var prefix = HeaderSize(reference.Revision, maximum, receipt);
        if (view.Length > maximum - prefix) throw OversizedView();
        var result = new byte[prefix + view.Length];
        WriteHeader(result, reference, proofs, receipt);
        view.CopyTo(result, prefix);
        return new(reference.RecordId, result);
    }

    internal static EncodedRecord BufferedView<T, TIdentity>(TIdentity reference, ITcpRecordProofs? proofs,
        IBufferedRecordProjection<T> projection, T current, int maximum, RecordReceipt? receipt)
        where TIdentity : IEnvelopeIdentity
    {
        var prefix = HeaderSize(reference.Revision, maximum, receipt);
        using var buffer = new PooledByteBufferWriter();
        WriteHeader(buffer.GetSpan(prefix), reference, proofs, receipt);
        buffer.Advance(prefix);
        projection.WriteView(buffer, current);
        if (buffer.WrittenSpan.Length > maximum) throw OversizedView();
        return new(reference.RecordId, buffer.WrittenSpan.ToArray());
    }

    private static RemoteStoreException OversizedView()
        => new(RemoteErrorCode.LimitExceeded, "Record view exceeds the negotiated limit.");

    private static int HeaderSize(long revision, int maximum, RecordReceipt? receipt)
    {
        int length = HeaderBytes + (receipt is null ? 0 : RecordReceipt.Size);
        if (revision <= 0 || maximum < length) throw OversizedView();
        return length;
    }

    private static void WriteHeader<TIdentity>(Span<byte> buffer, TIdentity identity, ITcpRecordProofs? proofs,
        RecordReceipt? receipt) where TIdentity : IEnvelopeIdentity
    {
        BinaryPrimitives.WriteInt64LittleEndian(buffer, identity.Revision);
        var destination = buffer[sizeof(long)..HeaderBytes];
        if (proofs is null) destination.Clear(); // Private search candidates reserve the full wire budget.
        else proofs.Write(identity.RecordId, identity.Revision, destination);
        receipt?.WriteTo(buffer[HeaderBytes..]);
    }

    internal static byte[] ReadProof(byte[] payload) => payload.AsSpan(sizeof(long), TcpRecordProofs.Size).ToArray();

    internal static TcpRecordReference Reference(string key, byte[] payload)
    {
        if (payload.Length < HeaderBytes || BinaryPrimitives.ReadInt64LittleEndian(payload) is not > 0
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
    ITcpSearchRegistration CreateSearch(TcpSearchOptions options);
    void Validate(TcpStoreRegistration registration, IDataAccessPolicy policy, TcpStoreHostOptions options);
    ITcpRecordSession Open(IRepositoryRevisionSession store, DataAccessScope scope, TransportLimits limits, ITcpRecordProofs proofs);
}

internal interface ITcpRecordSearch
{
    ValueTask<EncodedStoreResponse> ReadCandidatesAsync(EncodedStoreRequest request, CancellationToken token);
    EncodedRecord SignMatch(EncodedRecord match, long expectedRevision);
}

internal interface ITcpRecordSession : ITcpRecordSearch
{
    ValueTask<EncodedStoreResponse> ReadAsync(EncodedStoreRequest request, CancellationToken token);
    ValueTask<PreparedRecordCommit> PrepareAsync(EncodedStoreRequest request, DataAccessContext context, CancellationToken token);
}

internal sealed record PreparedRecordCommit(EncodedStoreRequest Write, EncodedStoreResponse Reply);
