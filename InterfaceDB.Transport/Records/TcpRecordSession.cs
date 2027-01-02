// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using System.Text;
using InterfaceDB.Contracts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Networking.Tcp.Records;

/// <summary>Lives under the host's exclusive scope lease. Only projected reads reach the wire.
/// Prepared writes go through the normal host ownership policy and revision store before publication.</summary>
internal sealed class TcpRecordSession<T>(IRepositoryRevisionSession store, TransportLimits limits, ITcpRecordProofs proofs,
    ITcpRecordProjection<T> projection, ITcpRecordWritePolicy<T> policy, ITcpRecordSync<T>? sync,
    ITcpRecordStorageFactory<T> storage, DataAccessScope scope) : ITcpRecordSession
    where T : class, IStoredContract<T>
{
    private ITcpRecordStorage<T>? _storage;
    private const string Clock = RepositoryRevisionStore.ClockKey;
    private static RemoteStoreException Limit() => new(RemoteErrorCode.LimitExceeded, "Record operation exceeds transport limits.");

    private static long Size(EncodedRecord record)
        => TransportValidation.RecordOverheadReserve + Encoding.UTF8.GetByteCount(record.Key) + record.Payload.LongLength;

    private RecordReceipt Receipt(T current)
    {
        var metadata = current.Envelope!.ExtensionMetadata;
        if (sync is not null) return sync.Read(metadata);
        if (metadata.AsSpan().StartsWith(EnvelopeExtensionMetadataLimits.SynchronizationPrefix))
            throw new InvalidDataException("This store requires synchronized record access.");
        return default;
    }

    private EncodedRecord Project<TIdentity>(TIdentity reference, T current, RecordReceipt receipt,
        ITcpRecordProofs? issuer) where TIdentity : IEnvelopeIdentity
    {
        // Tombstones keep the logical ID needed by a mapper, never the previous view.
        RecordReceipt? header = sync is null ? null : receipt;
        if (!receipt.Deleted && projection is IBufferedRecordProjection<T> buffered)
            return TcpRecordProtocol.BufferedView(reference, issuer, buffered, current, limits.MaximumPayloadBytes, header);
        var view = receipt.Deleted ? sync!.EncodeId(current) : projection.EncodeView(current);
        return TcpRecordProtocol.View(reference, issuer, view, limits.MaximumPayloadBytes, header);
    }

    private EncodedRecord Project(string id, byte[] bytes, long floor, ITcpRecordProofs? issuer)
    {
        var current = _storage!.Read(id, bytes, floor);
        return Project(current.Envelope!, current, Receipt(current), issuer);
    }

    public ValueTask<EncodedStoreResponse> ReadAsync(EncodedStoreRequest request, CancellationToken token)
        => ReadCoreAsync(request, proofs, token);

    // Project once under the current lease. Private candidates never go over TCP. Only
    // selected rows get a proof, in place, immediately before joining a response page.
    public ValueTask<EncodedStoreResponse> ReadCandidatesAsync(EncodedStoreRequest request, CancellationToken token)
    {
        if (sync is not null || request.Command is not (EncodedStoreCommand.Enumerate or EncodedStoreCommand.Changes
            or EncodedStoreCommand.Get or EncodedStoreCommand.GetMany))
            throw new InvalidOperationException("Only direct record searches can read candidates.");
        return ReadCoreAsync(request, null, token);
    }

    public EncodedRecord SignMatch(EncodedRecord match, long expectedRevision)
    {
        var identity = TcpRecordProtocol.Reference(match.Key, match.Payload);
        if (identity.Revision > expectedRevision)
            throw new StaleSearchReferenceException(match, identity.Revision);
        if (identity.Revision != expectedRevision)
            throw new InvalidDataException("A projected search result changed under its lease.");
        proofs.Write(identity.RecordId, identity.Revision, match.Payload.AsSpan(sizeof(long), TcpRecordProofs.Size));
        return match;
    }

    // Change records have been scoped and validated and carry no payload.
    // Keep the cursor and the original page unless a private clock needs removal.
    internal static EncodedStoreResponse VisibleChanges(EncodedStoreResponse changes)
    {
        var source = changes.Records!;
        int visible = 0;
        foreach (var record in source)
            if (record.Key != Clock) visible++;
        if (visible == source.Length) return changes;

        var filtered = visible == 0 ? Array.Empty<EncodedRecord>() : new EncodedRecord[visible];
        int next = 0;
        foreach (var record in source)
            if (record.Key != Clock) filtered[next++] = record;
        return changes with { Records = filtered };
    }

    private async ValueTask<EncodedStoreResponse> ReadCoreAsync(EncodedStoreRequest request,
        ITcpRecordProofs? issuer, CancellationToken token)
    {
        if (request.Command == EncodedStoreCommand.Changes)
        {
            var changes = await store.ExecuteAsync(request, token).ConfigureAwait(false);
            TransportValidation.Response(request, changes);
            return VisibleChanges(changes);
        }
        if (request.Command is not (EncodedStoreCommand.Get or EncodedStoreCommand.GetMany or EncodedStoreCommand.Enumerate))
            throw new InvalidDataException("Unexpected record read.");
        _storage ??= await storage.ResolveAsync(scope, limits.MaximumPayloadBytes, token).ConfigureAwait(false);
        if (request.Key is { } key) _storage.ValidateId(key);
        if (request.Keys is { } keys) foreach (var id in keys) _storage.ValidateId(id);
        var floor = await store.ReadCommittedFloorAsync(token).ConfigureAwait(false);
        while (true)
        {
            var page = await store.ExecuteAsync(request, token).ConfigureAwait(false);
            TransportValidation.Response(request, page);
            if (request.Command == EncodedStoreCommand.Get)
                return new() { Found = page.Found, Payload = page.Payload is null ? null
                    : Project(request.Key!, page.Payload, floor, issuer).Payload };

            // Raw records must never escape this projection. Fill the response array
            // directly and shorten it only for a private clock or a partial page.
            var source = page.Records!;
            var records = source.Length == 0 ? Array.Empty<EncodedRecord>() : new EncodedRecord[source.Length];
            int count = 0;
            long budget = limits.MaximumFrameBytes - TransportValidation.FrameOverheadReserve - limits.MaximumKeyBytes;
            foreach (var record in source)
            {
                token.ThrowIfCancellationRequested();
                if (record.Key == Clock) continue;
                var view = Project(record.Key, record.Payload, floor, issuer);
                if ((budget -= Size(view)) < 0)
                {
                    if (count == 0 || request.Command != EncodedStoreCommand.Enumerate) throw Limit();
                    return new() { Records = records[..count], NextAfterKey = records[count - 1].Key };
                }
                records[count++] = view;
            }
            if (count != 0 || page.NextAfterKey is null)
            {
                if (count != records.Length) Array.Resize(ref records, count);
                return new() { Records = records, NextAfterKey = page.NextAfterKey is null ? null : records[^1].Key };
            }
            // A one-record page containing the private clock must not look like the end of enumeration.
            request = request with { AfterKey = page.NextAfterKey };
        }
    }

    public async ValueTask<PreparedRecordCommit> PrepareAsync(EncodedStoreRequest request, DataAccessContext context,
        CancellationToken token)
    {
        var edits = request.Mutations!;
        var deleting = request.Command == EncodedStoreCommand.CommitTombstones;
        if (deleting && sync is null || sync is not null && edits.Any(e => e.Payload is null))
            throw new InvalidDataException("Invalid delete for this record protocol.");
        var upserts = edits.Count(m => m.Payload is not null);
        var range = store.Reservation;
        if (upserts > 0 && (range is null || range.Value.Last - range.Value.First + 1 != upserts)
            || upserts == 0 && range is not null)
            throw new InvalidDataException("A matching server revision reservation is required.");
        if (edits.Length + (upserts > 0 ? 1 : 0) > limits.MaximumBatchItems) throw Limit();

        // Authenticate the entire batch before loading any target or calling any record write rule.
        foreach (var edit in edits)
        {
            token.ThrowIfCancellationRequested();
            proofs.Verify(edit);
        }
        _storage ??= await storage.ResolveAsync(scope, limits.MaximumPayloadBytes, token).ConfigureAwait(false);
        var floor = await store.ReadCommittedFloorAsync(token).ConfigureAwait(false);
        if (range?.First <= floor) throw new InvalidDataException("Stale reservation.");
        var mutations = new EncodedMutation[edits.Length];
        var views = new List<EncodedRecord>(upserts);
        long replyBudget = limits.MaximumFrameBytes - TransportValidation.FrameOverheadReserve;
        long snapshotBudget = request.Payload is { } budget ? BinaryPrimitives.ReadInt64LittleEndian(budget) : long.MaxValue;
        long storeBudget = replyBudget - limits.MaximumKeyBytes;
        for (int index = 0; index < edits.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var edit = edits[index];
            _storage.ValidateId(edit.Key);
            var bytes = await store.GetAsync(edit.Key, token).ConfigureAwait(false);
            var current = bytes is null ? null : _storage.Read(edit.Key, bytes, floor);
            var previous = current is null ? default : Receipt(current);
            if ((current?.Envelope?.RevisionTimestampUtcMicroseconds ?? 0) != edit.ExpectedRevision)
                throw new RemoteStoreException(RemoteErrorCode.RevisionConflict, "The expected record revision has changed.");

            storeBudget -= TransportValidation.RecordOverheadReserve + Encoding.UTF8.GetByteCount(edit.Key);
            if (edit.Payload is null)
            {
                if (current is null || !policy.AllowDelete(context, edit.Key, current))
                    throw new UnauthorizedAccessException();
                mutations[index] = new(edit.Key, null);
                continue;
            }

            // Edit a fresh copy, so read-only values survive and policy can compare against the original.
            var recreating = previous.Deleted && !deleting;
            var copy = current is null || recreating ? null : EncryptedStorageFieldProcessor<T>.CloneForStorage(current);
            if (copy is not null) StoredContractEnvelopeAccessor<T>.SetEnvelope(copy, null);
            ReadOnlyMemory<byte> data = edit.Payload;
            RecordReceipt receipt = default;
            if (sync is not null)
            {
                // Only the operation ID is client-provided. The privileged delete command,
                // host capability check and AllowDelete determine whether this is a tombstone.
                receipt = RecordReceipt.Read(ref data);
                if (receipt.OperationId == Guid.Empty || receipt.Deleted != deleting)
                    throw new InvalidDataException("Invalid synchronization operation.");
                if (receipt.OperationId == previous.OperationId)
                    throw new InvalidDataException("A new edit requires a new operation ID.");
            }
            T candidate;
            if (deleting)
            {
                // A device can create and delete a local item before its first sync. Only its ID
                // is needed. Existing records always use the authoritative copy for authorization.
                candidate = copy ?? sync!.DecodeId(data);
                if (!sync!.EncodeId(candidate).AsSpan().SequenceEqual(data.Span))
                    throw new InvalidDataException("Invalid deletion identity.");
            }
            else
            {
                candidate = projection.ApplyEdit(copy, data);
            }
            if (candidate is null || candidate.Envelope is not null || copy is not null && candidate.GetType() != copy.GetType()
                || ((!deleting || current is null) && !policy.PrepareSave(context, edit.Key, recreating ? null : current, candidate))
                || (deleting && !policy.AllowDelete(context, edit.Key, current ?? candidate)))
                throw new UnauthorizedAccessException();
            if (sync is not null)
            {
                var candidateId = sync.EncodeId(candidate);
                if ((deleting && !candidateId.AsSpan().SequenceEqual(data.Span)) ||
                    (current is not null && !sync.EncodeId(current).AsSpan().SequenceEqual(candidateId)))
                    throw new InvalidDataException("A synchronized edit cannot move the logical record ID.");
            }

            var revision = checked(range!.Value.First + views.Count);
            var payload = _storage.Store(edit.Key, revision, current?.Envelope, candidate, sync?.Write(receipt), out var accepted);
            if ((storeBudget -= payload.Length) < 0) throw Limit();
            mutations[index] = new(edit.Key, payload);
            var view = Project(accepted, candidate, receipt, proofs);
            if ((replyBudget -= Size(view)) < 0 || (snapshotBudget -= view.Payload.Length) < 0) throw Limit();
            views.Add(view);
        }
        TransportValidation.CheckBatchBudget(mutations, limits);
        return new(new() { Command = EncodedStoreCommand.ApplyBatch, Mutations = mutations },
            new() { AffectedCount = edits.Length, Records = views.ToArray() });
    }
}
