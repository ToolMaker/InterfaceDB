// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.Binary;

namespace InterfaceDB.Networking.Tcp.Protocol;

/// <summary>A deliberately closed control frame schema. Domain payloads are never deserialized here.</summary>
internal static class TransportFrameCodec
{
    internal const int HeaderBytes = 44;
    internal const byte ProtocolVersion = 4;
    internal const int FieldCount = 18;
    internal const int MaximumSubscriptionControlFrameBytes = 1024;

    internal static ValueTask<WireMessage?> ReadSubscriptionControlAsync(Stream stream, TransportLimits limits,
        CancellationToken cancellationToken = default)
        => ReadAsync(stream, limits, Math.Min(limits.MaximumFrameBytes, MaximumSubscriptionControlFrameBytes), cancellationToken);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly SearchValues<char> UpperHexChars = SearchValues.Create("0123456789ABCDEF");

    internal static byte[] Encode(WireMessage message, TransportLimits limits)
    {
        using var frame = RentFrame(message, limits);
        return frame.Memory.ToArray();
    }

    // Complete validation and serialization before the first network write.
    // The caller owns the buffer until the asynchronous write has settled.
    internal static IMemoryOwner<byte> RentFrame(WireMessage message, TransportLimits limits)
        => RentFrame(message, limits, requestValidated: false);

    internal static IMemoryOwner<byte> RentFrame(WireMessage message, TransportLimits limits, bool requestValidated)
        => RentFrame(message, limits, requestValidated, ArrayPool<byte>.Shared);

    internal static IMemoryOwner<byte> RentFrame(WireMessage message, TransportLimits limits, bool requestValidated, ArrayPool<byte> pool)
    {
        ArgumentNullException.ThrowIfNull(message);
        limits.Validate();
        Validate(message, limits, alreadyDecoded: false, requestValidated: requestValidated);
        var initialCapacity = EstimateFrameCapacity(message, limits.MaximumFrameBytes);
        var body = SerializerRegistration.FrameWriters.Rent(limits.MaximumFrameBytes, initialCapacity, pool, HeaderBytes, Limit, Protocol);
        try
        {
            EncodeIntoValidated(body, message, limits);
            return body;
        }
        catch
        {
            body.Dispose();
            throw;
        }
    }

    // Each message has its own length, validation and digest. A bounded control
    // follows a normal request in the same rental without copying its payload.
    internal static IMemoryOwner<byte> RentRequestWithControl(WireMessage request, WireMessage control,
        TransportLimits limits, WireMessage? additional = null)
    {
        limits.Validate();
        Validate(request, limits, alreadyDecoded: false, requestValidated: true);
        Validate(control, limits, alreadyDecoded: false, requestValidated: false);
        if (additional is not null) Validate(additional, limits, alreadyDecoded: false, requestValidated: false);
        int capacity = EstimateFrameCapacity(request, limits.MaximumFrameBytes);
        var body = SerializerRegistration.FrameWriters.Rent(limits.MaximumFrameBytes, checked(capacity + 128),
            ArrayPool<byte>.Shared, HeaderBytes, Limit, Protocol);
        try
        {
            EncodeIntoValidated(body, request, limits);
            int offset = body.BeginNextFrame(Math.Min(1024, limits.MaximumFrameBytes));
            EncodeIntoValidated(body, control, limits, offset);
            if (additional is not null)
            {
                int next = body.BeginNextFrame(Math.Min(1024, limits.MaximumFrameBytes));
                EncodeIntoValidated(body, additional, limits, next);
            }
            return body;
        }
        catch
        {
            body.Dispose();
            throw;
        }
    }

    private static int EstimateFrameCapacity(WireMessage message, int maximumFrameBytes)
    {
        long estimate = HeaderBytes + 64;
        if (message.StoreAlias is { } alias) estimate += alias.Length + 4;
        if (message.AccessToken is { } token) estimate += token.Length + 4;
        if (message.RequestedScope is { } scope) estimate += scope.Length + 4;
        if (message.ScopeIdentity is { } scopeId) estimate += scopeId.Length + 4;
        if (message.StorageAccessId is { } accessId) estimate += accessId.Length + 4;
        if (message.UpdateKey is { } update) estimate += update.Length + 4;
        if (message.Manifest is not null) estimate += 512;
        if (message.Request is { } req)
        {
            if (req.Key is { } k) estimate += k.Length + 4;
            if (req.Payload is { } p) estimate += p.Length + 8;
            if (req.Keys is { } keys)
            {
                estimate += 8 + keys.Length * 4;
                for (int i = 0; i < keys.Length; i++) estimate += keys[i]?.Length ?? 0;
            }
            if (req.Mutations is { } mutations)
            {
                estimate += 8 + mutations.Length * 16;
                for (int i = 0; i < mutations.Length; i++)
                {
                    var m = mutations[i];
                    if (m is not null) estimate += (m.Key?.Length ?? 0) + (m.Payload?.Length ?? 0)
                        + (m.IdentityProof is null ? 0 : m.IdentityProof.Length + 2);
                }
            }
            if (req.AfterKey is { } ak) estimate += ak.Length + 4;
        }
        if (message.Response is { } resp)
        {
            if (resp.Payload is { } p) estimate += p.Length + 8;
            if (resp.Records is { } records)
            {
                estimate += 8 + records.Length * 12;
                for (int i = 0; i < records.Length; i++)
                {
                    var r = records[i];
                    if (r is not null) estimate += (r.Key?.Length ?? 0) + (r.Payload?.Length ?? 0);
                }
            }
            if (resp.NextAfterKey is { } nak) estimate += nak.Length + 4;
        }
        return (int)Math.Clamp(estimate, 256, maximumFrameBytes);
    }

    private static void EncodeIntoValidated(IBoundedValueWriter body, WireMessage message, TransportLimits limits, int offset = 0)
    {
        // All messages have one schema. Capability flags govern the operations
        // allowed on a lease, never which version of the frame to parse.
        body.Array(FieldCount);
        body.Integer((int)message.Kind);
        body.Integer(message.CorrelationId);
        body.String(message.StoreAlias, 128);
        WriteManifest(body, message.Manifest);
        WriteLimits(body, message.Limits);
        body.Integer((int)message.Capabilities);
        WriteRequest(body, message.Request, limits);
        WriteResponse(body, message.Response, limits);
        body.Integer((int)message.Error);
        body.Integer(message.TimeoutMilliseconds);
        body.String(message.AccessToken, TransportValidation.MaximumAccessTokenBytes);
        body.Integer((int)message.AuthenticationMode);
        body.String(message.RequestedScope, TransportValidation.MaximumControlStringBytes);
        body.String(message.ScopeIdentity, 128);
        body.String(message.StorageAccessId, 64);
        body.Integer((int)message.Features);
        body.String(message.UpdateKey, limits.MaximumKeyBytes);
        if (message.UpdateHeadroom is { } remaining) body.Integer(remaining);
        else body.Nil();
        var frame = body.Frame.Span[offset..];
        frame[..HeaderBytes].Clear();
        "IDBT"u8.CopyTo(frame);
        frame[4] = ProtocolVersion;
        BinaryPrimitives.WriteUInt32BigEndian(frame[8..12], (uint)(frame.Length - HeaderBytes));
        SHA256.HashData(frame[HeaderBytes..], frame[12..HeaderBytes]);
    }

    internal static async ValueTask WriteAsync(Stream stream, WireMessage message, TransportLimits limits,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var frame = RentFrame(message, limits);
        await WriteFramesAsync(stream, frame.Memory, message.Kind, 1, cancellationToken).ConfigureAwait(false);
    }

    internal static ValueTask WriteFramesAsync(Stream stream, ReadOnlyMemory<byte> bytes,
        WireMessageKind firstKind, int frames, CancellationToken cancellationToken)
    {
        var start = TcpPhaseTrace.Log.Start();
        if (InterfaceDB.Repositories.PageMeasurement.Current is { } page)
        {
            Interlocked.Add(ref page.Frames, frames);
            Interlocked.Add(ref page.Bytes, bytes.Length);
        }
        var write = stream.WriteAsync(bytes, cancellationToken);
        return start == 0 ? write : Observe(write, start, firstKind, frames, bytes.Length);

        static async ValueTask Observe(ValueTask write, long start, WireMessageKind kind, int frames, int length)
        {
            await write.ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(start).Ticks;
            TcpPhaseTrace.Log.FrameWrite((long)kind, frames, length);
            TcpPhaseTrace.Log.FrameSend((long)kind, length, elapsed);
        }
    }

    internal static ValueTask<WireMessage?> ReadAsync(Stream stream, TransportLimits limits,
        CancellationToken cancellationToken = default)
        => ReadAsync(stream, limits, limits.MaximumFrameBytes, cancellationToken);

    internal static async ValueTask<WireMessage?> ReadAsync(Stream stream, TransportLimits limits,
        int maximumTotalFrameBytes, CancellationToken cancellationToken = default, int replyOperation = 0)
    {
        limits.Validate();
        if (maximumTotalFrameBytes < HeaderBytes + 1 || maximumTotalFrameBytes > limits.MaximumFrameBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumTotalFrameBytes));
        var headerRental = ArrayPool<byte>.Shared.Rent(HeaderBytes);
        try
        {
            var header = headerRental.AsMemory(0, HeaderBytes);
            // Time the first ordinary read, without probing the stream for an extra byte.
            var start = TcpPhaseTrace.Log.Start();
            int read = await stream.ReadAsync(header, cancellationToken).ConfigureAwait(false);
            if (read == 0) return null;
            var first = start == 0 ? 0 : Stopwatch.GetTimestamp();
            if (read < HeaderBytes)
                await ReadRemainderAsync(stream, header[read..], cancellationToken).ConfigureAwait(false);
            var headerEnd = start == 0 || read == HeaderBytes ? first : Stopwatch.GetTimestamp();
            var length = ParseHeaderLength(header.Span, maximumTotalFrameBytes);
            // Reuse frames up to 1 MiB from the shared pool without keeping very large
            // one-off responses pooled. Clear only the declared bytes we read before return.
            var rental = length <= 1024 * 1024 ? ArrayPool<byte>.Shared.Rent((int)length) : null;
            var body = (rental ?? new byte[(int)length]).AsMemory(0, (int)length);
            try
            {
                var observation = start == 0 ? null : new BodyReadObservation();
                await ReadRemainderAsync(stream, body, cancellationToken, observation).ConfigureAwait(false);
                var bodyEnd = start == 0 ? 0 : Stopwatch.GetTimestamp();
                // Binary fields are copied into owned arrays by Decode.
                var message = VerifyAndDecode(body, header.Span.Slice(12, 32), limits);
                if (InterfaceDB.Repositories.PageMeasurement.Current is { } page)
                {
                    Interlocked.Increment(ref page.Frames);
                    Interlocked.Add(ref page.Bytes, HeaderBytes + body.Length);
                }
                if (observation is not null)
                {
                    var end = Stopwatch.GetTimestamp();
                    observation.Emit();
                    TcpPhaseTrace.Log.FrameRead((long)message.Kind,
                        message.Request is { } request ? (long)request.Command : replyOperation,
                        HeaderBytes + body.Length, Stopwatch.GetElapsedTime(start, first).Ticks,
                        Stopwatch.GetElapsedTime(first, headerEnd).Ticks, Stopwatch.GetElapsedTime(headerEnd, bodyEnd).Ticks,
                        Stopwatch.GetElapsedTime(bodyEnd, end).Ticks);
                }
                return message;
            }
            finally
            {
                if (rental is not null)
                {
                    rental.AsSpan(0, (int)length).Clear();
                    ArrayPool<byte>.Shared.Return(rental, clearArray: false);
                }
            }
        }
        finally
        {
            headerRental.AsSpan(0, HeaderBytes).Clear();
            ArrayPool<byte>.Shared.Return(headerRental, clearArray: false);
        }
    }

    private static uint ParseHeaderLength(ReadOnlySpan<byte> header, int maximumTotalFrameBytes)
    {
        if (!header[..4].SequenceEqual("IDBT"u8) || header[4] != ProtocolVersion
            || header[5] != 0 || header[6] != 0 || header[7] != 0)
            throw Protocol("Unsupported transport frame header.");
        var length = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(8, 4));
        if (length > maximumTotalFrameBytes - HeaderBytes) throw Limit();
        if (length == 0) throw Protocol("The transport frame body is empty.");
        return length;
    }

    private static WireMessage VerifyAndDecode(ReadOnlyMemory<byte> body, ReadOnlySpan<byte> expectedHash, TransportLimits limits)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(body.Span, digest);
        if (!CryptographicOperations.FixedTimeEquals(digest, expectedHash))
            throw Protocol("Transport frame checksum mismatch.");
        return Decode(body, limits);
    }

    // Only created when a verbose listener is attached. Publish both events after
    // verification, outside the measured intervals, including for fragmented frames.
    private sealed class BodyReadObservation
    {
        private int _reads, _longestOffset, _longestBytes;
        private long _longest = -1;

        public void Record(int offset, int count, long start)
        {
            _reads++;
            var elapsed = Stopwatch.GetElapsedTime(start).Ticks;
            if (elapsed <= _longest) return;
            _longest = elapsed;
            _longestOffset = offset;
            _longestBytes = count;
        }

        public void Emit() => TcpPhaseTrace.Log.FrameBodyRead(_reads, _longestOffset, _longestBytes, _longest);
    }

    private static async ValueTask ReadRemainderAsync(Stream stream, Memory<byte> buffer,
        CancellationToken cancellationToken, BodyReadObservation? observation = null)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var start = observation is null ? 0 : Stopwatch.GetTimestamp();
            var read = await stream.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw Protocol("Truncated transport frame.");
            }
            observation?.Record(offset, read, start);
            offset += read;
        }
    }

    private static WireMessage Decode(ReadOnlyMemory<byte> body, TransportLimits limits)
    {
        try
        {
            return SerializerRegistration.Sequences.Read<FrameDecoder, WireMessage>(body, new(limits));
        }
        catch (Exception exception) when (SerializerRegistration.Sequences.IsMalformed(exception) || exception is EndOfStreamException
            or InvalidOperationException or OverflowException or ArgumentException)
        {
            throw new RemoteStoreException(RemoteErrorCode.ProtocolError, "Malformed transport message.", exception);
        }
    }

    private readonly struct FrameDecoder(TransportLimits limits) : ISequenceDecoder<WireMessage>
    {
        public WireMessage Decode<TReader>(ref TReader reader) where TReader : ISequenceReader, allows ref struct
        {
            if (!reader.TryReadArrayHeader(out var fields) || fields != FieldCount)
                throw Protocol("Invalid transport message shape.");
            var message = new WireMessage
            {
                Kind = (WireMessageKind)reader.ReadInt32(),
                CorrelationId = reader.ReadInt64(),
                StoreAlias = String(ref reader, 128),
                Manifest = ReadManifest(ref reader),
                Limits = ReadLimits(ref reader),
                Capabilities = (EncodedStoreCapabilities)reader.ReadInt32(),
                Request = ReadRequest(ref reader, limits),
                Response = ReadResponse(ref reader, limits),
                Error = (RemoteErrorCode)reader.ReadInt32(),
                TimeoutMilliseconds = reader.ReadInt32(),
                AccessToken = String(ref reader, TransportValidation.MaximumAccessTokenBytes),
                AuthenticationMode = (TcpStoreAuthenticationMode)reader.ReadInt32(),
                RequestedScope = String(ref reader, TransportValidation.MaximumControlStringBytes),
                ScopeIdentity = String(ref reader, 128),
                StorageAccessId = String(ref reader, 64),
                Features = (RepositoryFeatures)reader.ReadInt32(),
                UpdateKey = String(ref reader, limits.MaximumKeyBytes),
                UpdateHeadroom = reader.TryReadNil() ? null : reader.ReadInt64()
            };
            if (!reader.End) throw Protocol("Trailing transport message data.");
            Validate(message, limits, alreadyDecoded: true, requestValidated: false);
            return message;
        }
    }

    private static void Validate(WireMessage message, TransportLimits limits, bool alreadyDecoded = false, bool requestValidated = false)
    {
        try
        {
            if (!Enum.IsDefined(message.Kind) || !Enum.IsDefined(message.Error) || !Enum.IsDefined(message.AuthenticationMode)
                || (message.Capabilities & ~TransportValidation.KnownCapabilities) != 0
                || message.CorrelationId < 0 || message.TimeoutMilliseconds < 0)
                throw Protocol("Invalid transport message fields.");
            if (!alreadyDecoded)
            {
                CheckString(message.StoreAlias, 128);
                CheckString(message.AccessToken, TransportValidation.MaximumAccessTokenBytes);
                CheckString(message.RequestedScope, TransportValidation.MaximumControlStringBytes);
                CheckString(message.ScopeIdentity, 128);
            }
            bool hello = message.Kind is WireMessageKind.Hello or WireMessageKind.RecordHello
                or WireMessageKind.Subscribe or WireMessageKind.Discover or WireMessageKind.DescribeContract;
            if (message.Features != RepositoryFeatures.None
                && (message.Kind is not (WireMessageKind.Hello or WireMessageKind.RecordHello or WireMessageKind.HelloResult or WireMessageKind.Discover)
                    || message.Kind == WireMessageKind.Discover && message.Features != RepositoryFeatures.ConnectionLogin
                    || message.Error != RemoteErrorCode.None
                    || (message.Features & ~(RepositoryFeatures.Search | RepositoryFeatures.KeyedReads | RepositoryFeatures.ConnectionLogin | RepositoryFeatures.CommitCursors
                        | RepositoryFeatures.ConcurrentUpdate | RepositoryFeatures.CommittedRead)) != 0
                    || (message.Features & RepositoryFeatures.CommittedRead) != 0
                        && (message.Kind is not (WireMessageKind.Hello or WireMessageKind.HelloResult)
                            || (message.Features & (RepositoryFeatures.ConcurrentUpdate | RepositoryFeatures.CommitCursors)) != 0)
                    || (message.Features & RepositoryFeatures.CommitCursors) != 0
                        && (message.Features & RepositoryFeatures.KeyedReads) == 0
                    || (message.Features & RepositoryFeatures.ConnectionLogin) != 0 && message.AuthenticationMode != TcpStoreAuthenticationMode.Provider))
                throw Protocol("Invalid repository features.");
            bool update = (message.Features & RepositoryFeatures.ConcurrentUpdate) != 0;
            const RepositoryFeatures required = RepositoryFeatures.KeyedReads | RepositoryFeatures.ConnectionLogin;
            if (update && (message.Kind is not (WireMessageKind.Hello or WireMessageKind.HelloResult)
                    || (message.Features & required) != required || message.Request is not null)
                || (update && message.Kind == WireMessageKind.Hello) != (message.UpdateKey is not null)
                || message.UpdateKey is { } key && (string.IsNullOrWhiteSpace(key)
                    || key == RepositoryRevisionStore.ClockKey || !ScopedEncodedStore.IsUnpartitioned(key))
                || message.UpdateHeadroom.HasValue && (message.UpdateHeadroom < 0 || message.Kind != WireMessageKind.Request
                    || message.Request is not { Command: EncodedStoreCommand.ApplyBatch, Mutations: [{ Payload: not null }] }))
                throw Protocol("Invalid concurrent update extension.");
            if (message.StorageAccessId is { } declaration && (declaration.Length != 64
                || declaration.AsSpan().IndexOfAnyExcept(UpperHexChars) >= 0
                || (!hello && message.Kind != WireMessageKind.HelloResult)))
                throw Protocol("Invalid storage access declaration.");
            if (!hello && (message.RequestedScope is not null
                || message.ScopeIdentity is not null && message.Kind != WireMessageKind.HelloResult))
                throw Protocol("Unexpected data scope fields.");
            if (message.RequestedScope is not null) TransportValidation.ControlString(message.RequestedScope, false);
            if (message.ScopeIdentity is not null) TransportValidation.ControlString(message.ScopeIdentity, false);
            // Slot 10 remains a JWT in existing modes; Provider mode uses bounded provider credentials
            // on requests and a non-secret authenticated identity receipt on successful HelloResult.
            if (message.AccessToken is not null && !hello
                    && !(message.AuthenticationMode == TcpStoreAuthenticationMode.Provider && message.Kind is WireMessageKind.CreateAccount or WireMessageKind.HelloResult)
                || message.AuthenticationMode != TcpStoreAuthenticationMode.MutualTls
                    && !hello && message.Kind is not (WireMessageKind.HelloResult or WireMessageKind.CreateAccount or WireMessageKind.AccountResult))
                throw Protocol("Unexpected authentication fields.");
            if (message.StoreAlias is not null) TransportValidation.Alias(message.StoreAlias);
            if (message.Manifest is { } manifest)
            {
                if (!alreadyDecoded)
                {
                    CheckString(manifest.ApiVersion, TransportValidation.MaximumControlStringBytes);
                    CheckString(manifest.StorageEngine, TransportValidation.MaximumControlStringBytes);
                    CheckString(manifest.StorageFormat, TransportValidation.MaximumControlStringBytes);
                    CheckString(manifest.EnvelopeFormat, TransportValidation.MaximumControlStringBytes);
                    CheckString(manifest.ContractIdentity, TransportValidation.MaximumControlStringBytes);
                    CheckString(manifest.ContractVersion, TransportValidation.MaximumControlStringBytes);
                    CheckString(manifest.ContractSchemaHash, TransportValidation.MaximumControlStringBytes);
                    CheckString(manifest.ImplementationManifestHash, TransportValidation.MaximumControlStringBytes);
                    CheckString(manifest.IndexDefinitionHash, TransportValidation.MaximumControlStringBytes);
                    CheckString(manifest.ApprovedBuildIdentity, TransportValidation.MaximumControlStringBytes);
                }
                manifest.Validate();
            }
            message.Limits?.Validate();
            if (message.Request is { } request)
            {
                if (!alreadyDecoded)
                {
                    CheckString(request.Key, limits.MaximumKeyBytes);
                    CheckString(request.AfterKey, limits.MaximumKeyBytes);
                    CheckBinary(request.Payload, limits);
                    if (request.Keys is { } keys)
                    {
                        CheckCount(keys.Length, limits.MaximumBatchItems);
                        for (int i = 0; i < keys.Length; i++) CheckString(keys[i], limits.MaximumKeyBytes);
                    }
                    if (request.Mutations is { } mutations)
                    {
                        CheckCount(mutations.Length, limits.MaximumBatchItems);
                        for (int i = 0; i < mutations.Length; i++)
                        {
                            var mutation = mutations[i];
                            if (mutation is null) throw Protocol("A mutation is missing.");
                            CheckString(mutation.Key, limits.MaximumKeyBytes);
                            CheckBinary(mutation.Payload, limits);
                        }
                    }
                }
                if (request.PageSize > (request.Command == EncodedStoreCommand.ReserveRevisions
                    ? limits.MaximumBatchItems : limits.MaximumPageItems)) throw Limit();
                if (!requestValidated) TransportValidation.Request(request, limits, skipUtf8LengthCheck: alreadyDecoded);
            }
            if (message.Response is { } response)
            {
                if (response.AffectedCount < 0) throw Protocol("Invalid affected count.");
                if (!alreadyDecoded)
                {
                    CheckBinary(response.Payload, limits);
                    CheckString(response.NextAfterKey, limits.MaximumKeyBytes);
                }
                if (response.NextAfterKey is not null && string.IsNullOrWhiteSpace(response.NextAfterKey))
                    throw Protocol("An enumeration cursor is empty.");
                if (response.Records is { } records)
                {
                    if (!alreadyDecoded) CheckCount(records.Length, Math.Max(limits.MaximumBatchItems, limits.MaximumPageItems));
                    for (int i = 0; i < records.Length; i++)
                    {
                        var record = records[i];
                        if (record is null || string.IsNullOrWhiteSpace(record.Key) || record.Payload is null)
                            throw Protocol("An encoded record is incomplete.");
                        if (!alreadyDecoded)
                        {
                            CheckString(record.Key, limits.MaximumKeyBytes);
                            CheckBinary(record.Payload, limits);
                        }
                    }
                }
            }
        }
        catch (ArgumentException exception)
        {
            throw new RemoteStoreException(RemoteErrorCode.ProtocolError, "Invalid transport message fields.", exception);
        }
    }

    private static void CheckString(string? value, int maximum)
    {
        if (value is not null && Utf8.GetByteCount(value) > maximum) throw Limit();
    }

    private static void CheckBinary(byte[]? value, TransportLimits limits)
    {
        if (value is not null && value.Length > limits.MaximumPayloadBytes) throw Limit();
    }

    private static void CheckCount(int count, int maximum)
    {
        if (count < 0) throw Protocol("Invalid collection count.");
        if (count > maximum) throw Limit();
    }

    private static void Shape<TReader>(ref TReader reader, int count)
        where TReader : ISequenceReader, allows ref struct
    {
        if (!reader.TryReadArrayHeader(out var actual) || actual != count)
            throw Protocol("Invalid transport message shape.");
    }

    private static int CollectionCount<TReader>(ref TReader reader, int maximum)
        where TReader : ISequenceReader, allows ref struct
    {
        if (!reader.TryReadArrayHeader(out var count)) throw Protocol("Truncated collection header.");
        CheckCount(count, maximum);
        return count;
    }

    private static string? String<TReader>(ref TReader reader, int maximum)
        where TReader : ISequenceReader, allows ref struct
    {
        var bytes = reader.ReadStringSequence();
        if (bytes is null) return null;
        if (bytes.Value.Length > maximum) throw Limit();
        return bytes.Value.IsSingleSegment
            ? Utf8.GetString(bytes.Value.FirstSpan)
            : Utf8.GetString(bytes.Value.ToArray());
    }

    private static byte[]? Binary<TReader>(ref TReader reader, TransportLimits limits)
        where TReader : ISequenceReader, allows ref struct
        => Binary(ref reader, limits.MaximumPayloadBytes);

    private static byte[]? Binary<TReader>(ref TReader reader, int maximum)
        where TReader : ISequenceReader, allows ref struct
    {
        if (!reader.IsBinaryOrNil)
            throw Protocol("Expected a binary payload.");
        var bytes = reader.ReadBytes();
        if (bytes is null) return null;
        var sequence = bytes.Value;
        if (sequence.Length > maximum) throw Limit();
        if (sequence.Length == 0) return [];
        return sequence.IsSingleSegment ? sequence.FirstSpan.ToArray() : sequence.ToArray();
    }

    private static CompatibilityManifest? ReadManifest<TReader>(ref TReader reader)
        where TReader : ISequenceReader, allows ref struct
    {
        if (reader.TryReadNil()) return null;
        Shape(ref reader, 10);
        return new()
        {
            ApiVersion = String(ref reader, 1024)!, StorageEngine = String(ref reader, 1024)!,
            StorageFormat = String(ref reader, 1024)!, EnvelopeFormat = String(ref reader, 1024)!,
            ContractIdentity = String(ref reader, 1024)!, ContractVersion = String(ref reader, 1024)!,
            ContractSchemaHash = String(ref reader, 1024)!, ImplementationManifestHash = String(ref reader, 1024)!,
            IndexDefinitionHash = String(ref reader, 1024)!, ApprovedBuildIdentity = String(ref reader, 1024)
        };
    }

    private static TransportLimits? ReadLimits<TReader>(ref TReader reader)
        where TReader : ISequenceReader, allows ref struct
    {
        if (reader.TryReadNil()) return null;
        Shape(ref reader, 5);
        return new()
        {
            MaximumFrameBytes = reader.ReadInt32(), MaximumPayloadBytes = reader.ReadInt32(),
            MaximumKeyBytes = reader.ReadInt32(), MaximumBatchItems = reader.ReadInt32(),
            MaximumPageItems = reader.ReadInt32()
        };
    }

    private static EncodedStoreRequest? ReadRequest<TReader>(ref TReader reader, TransportLimits limits)
        where TReader : ISequenceReader, allows ref struct
    {
        if (reader.TryReadNil()) return null;
        Shape(ref reader, 7);
        var command = (EncodedStoreCommand)reader.ReadInt32();
        var key = String(ref reader, limits.MaximumKeyBytes);
        var payload = Binary(ref reader, limits);
        string[]? keys = null;
        if (!reader.TryReadNil())
        {
            var count = CollectionCount(ref reader, limits.MaximumBatchItems);
            keys = new string[count];
            for (var index = 0; index < count; index++) keys[index] = String(ref reader, limits.MaximumKeyBytes)!;
        }
        EncodedMutation[]? mutations = null;
        if (!reader.TryReadNil())
        {
            var count = CollectionCount(ref reader, limits.MaximumBatchItems);
            mutations = new EncodedMutation[count];
            for (var index = 0; index < count; index++)
            {
                bool records = command is EncodedStoreCommand.CommitRecords or EncodedStoreCommand.CommitTombstones;
                Shape(ref reader, records ? 4 : 2);
                var recordId = String(ref reader, limits.MaximumKeyBytes)!;
                long? revision = records ? reader.ReadInt64() : null;
                var proof = records ? Binary(ref reader, TcpRecordProofs.Size) : null;
                mutations[index] = new(recordId, Binary(ref reader, limits)) { ExpectedRevision = revision, IdentityProof = proof };
            }
        }
        return new()
        {
            Command = command, Key = key, Payload = payload, Keys = keys, Mutations = mutations,
            AfterKey = String(ref reader, limits.MaximumKeyBytes), PageSize = reader.ReadInt32()
        };
    }

    private static EncodedStoreResponse? ReadResponse<TReader>(ref TReader reader, TransportLimits limits)
        where TReader : ISequenceReader, allows ref struct
    {
        if (reader.TryReadNil()) return null;
        Shape(ref reader, 5);
        var found = reader.ReadBoolean();
        var payload = Binary(ref reader, limits);
        EncodedRecord[]? records = null;
        if (!reader.TryReadNil())
        {
            var count = CollectionCount(ref reader, Math.Max(limits.MaximumBatchItems, limits.MaximumPageItems));
            records = new EncodedRecord[count];
            for (var index = 0; index < count; index++)
            {
                Shape(ref reader, 2);
                records[index] = new(String(ref reader, limits.MaximumKeyBytes)!, Binary(ref reader, limits)!);
            }
        }
        return new()
        {
            Found = found, Payload = payload, Records = records,
            NextAfterKey = String(ref reader, limits.MaximumKeyBytes), AffectedCount = reader.ReadInt32()
        };
    }

    private static void WriteManifest(IBoundedValueWriter writer, CompatibilityManifest? manifest)
    {
        if (manifest is null) { writer.Nil(); return; }
        writer.Array(10);
        writer.String(manifest.ApiVersion, 1024); writer.String(manifest.StorageEngine, 1024);
        writer.String(manifest.StorageFormat, 1024); writer.String(manifest.EnvelopeFormat, 1024);
        writer.String(manifest.ContractIdentity, 1024); writer.String(manifest.ContractVersion, 1024);
        writer.String(manifest.ContractSchemaHash, 1024); writer.String(manifest.ImplementationManifestHash, 1024);
        writer.String(manifest.IndexDefinitionHash, 1024); writer.String(manifest.ApprovedBuildIdentity, 1024);
    }

    private static void WriteLimits(IBoundedValueWriter writer, TransportLimits? limits)
    {
        if (limits is null) { writer.Nil(); return; }
        writer.Array(5);
        writer.Integer(limits.MaximumFrameBytes); writer.Integer(limits.MaximumPayloadBytes);
        writer.Integer(limits.MaximumKeyBytes); writer.Integer(limits.MaximumBatchItems);
        writer.Integer(limits.MaximumPageItems);
    }

    private static void WriteRequest(IBoundedValueWriter writer, EncodedStoreRequest? request, TransportLimits limits)
    {
        if (request is null) { writer.Nil(); return; }
        writer.Array(7);
        writer.Integer((int)request.Command); writer.String(request.Key, limits.MaximumKeyBytes);
        writer.Binary(request.Payload, limits.MaximumPayloadBytes);
        if (request.Keys is { } keys)
        {
            CheckCount(keys.Length, limits.MaximumBatchItems);
            writer.Array(keys.Length);
            foreach (var key in keys) writer.String(key, limits.MaximumKeyBytes);
        }
        else writer.Nil();
        if (request.Mutations is { } mutations)
        {
            CheckCount(mutations.Length, limits.MaximumBatchItems);
            writer.Array(mutations.Length);
            foreach (var mutation in mutations)
            {
                writer.Array(mutation.ExpectedRevision.HasValue ? 4 : 2);
                writer.String(mutation.Key, limits.MaximumKeyBytes);
                if (mutation.ExpectedRevision is { } revision)
                {
                    writer.Integer(revision);
                    writer.Binary(mutation.IdentityProof, TcpRecordProofs.Size);
                }
                writer.Binary(mutation.Payload, limits.MaximumPayloadBytes);
            }
        }
        else writer.Nil();
        writer.String(request.AfterKey, limits.MaximumKeyBytes); writer.Integer(request.PageSize);
    }

    private static void WriteResponse(IBoundedValueWriter writer, EncodedStoreResponse? response, TransportLimits limits)
    {
        if (response is null) { writer.Nil(); return; }
        writer.Array(5); writer.Boolean(response.Found); writer.Binary(response.Payload, limits.MaximumPayloadBytes);
        if (response.Records is { } records)
        {
            CheckCount(records.Length, Math.Max(limits.MaximumBatchItems, limits.MaximumPageItems));
            writer.Array(records.Length);
            foreach (var record in records)
            {
                writer.Array(2); writer.String(record.Key, limits.MaximumKeyBytes);
                writer.Binary(record.Payload, limits.MaximumPayloadBytes);
            }
        }
        else writer.Nil();
        writer.String(response.NextAfterKey, limits.MaximumKeyBytes); writer.Integer(response.AffectedCount);
    }

    private static RemoteStoreException Protocol(string message) => new(RemoteErrorCode.ProtocolError, message);
    private static RemoteStoreException Limit() => new(RemoteErrorCode.LimitExceeded, "Transport resource limit exceeded.");
}
