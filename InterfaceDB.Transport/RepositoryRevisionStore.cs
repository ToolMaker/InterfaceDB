// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Networking.Tcp;

/// <summary>Authorizes preservation of an externally supplied revision. Ordinary writes do not need this grant.</summary>
public interface IRepositoryRevisionImportPolicy
{
    bool AuthorizeImport(DataAccessContext context, DataAccessScope authorizedScope, long sourceRevision);
}

internal readonly record struct ReservedRevisions(long First, long Last, bool Imported = false);

internal interface IRepositoryRevisionSession : IEncodedEnvelopeStore
{
    ReservedRevisions? Reservation { get; }
    ValueTask<long> ReadCommittedFloorAsync(CancellationToken token);
}

/// <summary>
/// Session-scoped metadata authority over an already authorized data scope. The host holds the
/// scope through completion, including uncertain commits. A negotiated update shares only
/// its preparation phase with other distinct keys. Payloads remain opaque.
/// </summary>
internal sealed class RepositoryRevisionStore(IEncodedEnvelopeStore inner, TimeProvider time,
    TransportLimits limits, IUpdateSession? update = null) : IRepositoryRevisionSession
{
    public ReservedRevisions? Reservation { get; private set; }
    public async ValueTask<long> ReadCommittedFloorAsync(CancellationToken token)
        => await inner.GetAsync(ClockKey, token).ConfigureAwait(false) is { } bytes ? DecodeClock(bytes) : 0;
    internal const string ClockKey = ".idb-remote-repository-clock-v1";
    public EncodedStoreCapabilities Capabilities => inner.Capabilities | EncodedStoreCapabilities.ReserveRevisions;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken cancellationToken = default)
    {
        // Snapshot before checking: callers cannot replace a batch slot after validation.
        if (request.Mutations is not null)
        {
            var copy = request.Mutations.ToArray();
            request = request with { Mutations = copy };
            for (int i = 0; i < copy.Length; i++)
                if (copy[i].Key == ClockKey)
                    throw Reject("The repository revision clock is server-owned.");
        }
        else if (request.Command is EncodedStoreCommand.Put or EncodedStoreCommand.Delete && request.Key == ClockKey)
        {
            throw Reject("The repository revision clock is server-owned.");
        }
        update?.Validate(request, Reservation.HasValue);
        if (request.Command != EncodedStoreCommand.ReserveRevisions)
        {
            if (Reservation is not { } reserved || request.Command is not
                (EncodedStoreCommand.Put or EncodedStoreCommand.Delete or EncodedStoreCommand.ApplyBatch))
            {
                var read = await inner.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
                update?.Observe(request, read);
                return read;
            }
            var mutations = request.Command == EncodedStoreCommand.ApplyBatch ? request.Mutations!
                : [new EncodedMutation(request.Key!, request.Command == EncodedStoreCommand.Delete ? null : request.Payload)];
            // Commit the reserved high-water mark in the SAME atomic batch as its records.
            // Validation/capacity rejections must leave both data and durable clock unchanged.
            if (mutations.Length >= limits.MaximumBatchItems)
                throw new EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded,
                    "The atomic batch requires one additional slot for its revision clock.");
            EncodedMutation[] batch = [.. mutations, new(ClockKey, EncodeClock(reserved.Last))];
            TransportValidation.CheckBatchBudget(batch, limits);
            if (update is not null)
            {
                var committed = await update.CommitAsync(inner, request, reserved.Last, limits, cancellationToken)
                    .ConfigureAwait(false);
                Reservation = null;
                return committed;
            }
            var result = await inner.ExecuteAsync(new()
            {
                Command = EncodedStoreCommand.ApplyBatch, Mutations = batch,
                CaptureCommitCursors = request.CaptureCommitCursors
            }, cancellationToken).ConfigureAwait(false);
            Reservation = null;
            var affected = result.AffectedCount - 1;
            return new()
            {
                AffectedCount = affected, Found = request.Command == EncodedStoreCommand.Delete && affected != 0,
                CommitCursors = request.CaptureCommitCursors ? result.CommitCursors : null
            };
        }

        TransportValidation.Request(request, limits);
        var imported = request.Payload is null ? 0 : BinaryPrimitives.ReadInt64LittleEndian(request.Payload);
        var floor = Math.Max(await ReadCommittedFloorAsync(cancellationToken).ConfigureAwait(false), Reservation?.Last ?? 0);
        long first, last;
        try
        {
            first = Math.Max((time.GetUtcNow().UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10,
                checked(Math.Max(floor, imported) + 1));
            if (update is not null) first = update.Reserve(first);
            last = checked(first + request.PageSize - 1);
            // Always leave room for the next revision. Existing exhausted stores require explicit recovery.
            if (first <= 0 || last == long.MaxValue) throw new OverflowException();
        }
        catch (OverflowException) { throw Reject("The repository revision clock is exhausted; controlled recovery is required."); }
        // The admitted session owns this reservation. It becomes durable only with a record commit;
        // abandoned reservations are never exposed as accepted entity revisions.
        Reservation = new(first, last, Imported: imported > 0);
        var range = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(range, first);
        BinaryPrimitives.WriteInt64LittleEndian(range.AsSpan(8), last);
        return new() { Payload = range };
    }

    internal static long DecodeClock(byte[] bytes)
    {
        if (bytes.Length != 16) throw new InvalidDataException("Invalid repository revision clock.");
        var floor = BinaryPrimitives.ReadInt64LittleEndian(bytes);
        if (floor < 0 || BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8)) != ~floor)
            throw new InvalidDataException("Invalid repository revision clock.");
        return floor;
    }
    internal static byte[] EncodeClock(long floor)
    {
        var bytes = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, floor);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), ~floor);
        return bytes;
    }
    private static EncodedStoreRequestRejectedException Reject(string message)
        => new(RemoteErrorCode.InvalidRequest, message);
}
