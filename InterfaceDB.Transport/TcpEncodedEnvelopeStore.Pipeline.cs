// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Networking.Tcp;

public sealed partial class TcpEncodedEnvelopeStore
{
    // Created only after the server admits a named, non-import single update.
    // This state never follows the TLS connection into another lease.
    internal sealed class UpdatePipeline(string updateKey)
    {
        internal static readonly EncodedStoreRequest SingleRevision =
            new() { Command = EncodedStoreCommand.ReserveRevisions, PageSize = 1 };

        private bool _requested;
        private WireMessage? _reservation;
        internal bool HasUnclaimedReservation => _reservation is not null;

        internal bool CanReserveWith(EncodedStoreRequest request)
            => !_requested && request is { Command: EncodedStoreCommand.GetMany,
                Keys: [RepositoryRevisionStore.ClockKey, ..] } && request.Keys.Length >= 2
                && request.Keys[^1] == updateKey;

        internal bool CanReleaseWith(EncodedStoreRequest request)
            => _requested && _reservation is null &&
                request is { Command: EncodedStoreCommand.ApplyBatch, UpdateHeadroom: >= 0,
                    Mutations: [{ Payload: not null } change] } && change.Key == updateKey;

        internal void Remember(WireMessage reply)
        {
            _requested = true;
            _reservation = reply;
        }

        internal WireMessage? Take(EncodedStoreRequest request)
        {
            if (request.Command != EncodedStoreCommand.ReserveRevisions)
            {
                if (_reservation is not null && request.IsMutation)
                    throw new InvalidOperationException("A pending reservation must be claimed before a write.");
                return null;
            }
            _requested = true;
            if (_reservation is null) return null;
            if (request != SingleRevision)
                throw new InvalidOperationException("The pending reservation is for one ordinary update.");
            var result = _reservation;
            _reservation = null;
            return result;
        }
    }

    private static ValueTask<WireMessage?> ReadReplyAsync(Stream stream, TransportLimits limits, int maximumBytes,
        CancellationToken token, int operation, bool dependent)
    {
        var start = TcpPhaseTrace.Log.Start();
        var pending = TransportFrameCodec.ReadAsync(stream, limits, maximumBytes, token, replyOperation: operation);
        return start == 0 ? pending : Observe(pending, operation, dependent, start);

        static async ValueTask<WireMessage?> Observe(ValueTask<WireMessage?> pending,
            int operation, bool dependent, long start)
        {
            try { return await pending.ConfigureAwait(false); }
            finally
            {
                TcpPhaseTrace.Log.ReplyWait(operation, dependent ? 1 : 0, Stopwatch.GetElapsedTime(start).Ticks);
            }
        }
    }

    internal static WireMessage ValidateReply(WireMessage? received, long id, EncodedStoreRequest request,
        bool commitCursors, TransportLimits limits)
    {
        var reply = received ?? throw new EndOfStreamException("The remote store closed before acknowledging the operation.");
        if (reply.Kind != WireMessageKind.Response || reply.CorrelationId != id
            || reply.StoreAlias is not null || reply.Manifest is not null || reply.Limits is not null
            || reply.Capabilities != EncodedStoreCapabilities.None || reply.Request is not null
            || reply.TimeoutMilliseconds != 0
            || (reply.Error == RemoteErrorCode.None) != (reply.Response is not null))
            throw new RemoteStoreException(RemoteErrorCode.ProtocolError, "Invalid or mismatched operation response.");
        if (reply.Error != RemoteErrorCode.None) return reply;
        if (commitCursors && reply.Response!.Payload is { } receipt && BatchCommitReceipt.Eligible(request))
        {
            // The acknowledgement remains subject to all ordinary shape and count
            // checks. A malformed response after dispatch is an uncertain commit.
            reply = reply with { Response = reply.Response with
            {
                Payload = null, CommitCursors = BatchCommitReceipt.Read(receipt, limits.MaximumKeyBytes)
            } };
        }
        TransportValidation.Response(request, reply.Response!);
        return reply;
    }
}
