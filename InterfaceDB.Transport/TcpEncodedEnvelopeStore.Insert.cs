// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Networking.Tcp;

/// <summary>Optional preparation on one authorized lease. No reservation is transferable.</summary>
internal interface IBatchInsertLease
{
    void PrepareInsert(int count);
    bool IsPreparedInsert { get; }
}

public sealed partial class TcpEncodedEnvelopeStore : IBatchInsertLease
{
    private InsertPipeline? _insert;

    void IBatchInsertLease.PrepareInsert(int count)
    {
        // No reads, grants or pending responses can cross a lease boundary.
        if (CommitCursors && Pipeline is null && _attachedRead is null && _correlationId == 1
            && count > 1 && count < Limits.MaximumBatchItems && _insert is null)
            _insert = new(count);
    }

    bool IBatchInsertLease.IsPreparedInsert => _insert?.Claimed == true;

    // The first window, current clock and ordinary reservation are independent
    // under a single exclusive lease. They still carry separate request IDs,
    // deadlines and authorization. The actual mutation is always a later write.
    internal sealed class InsertPipeline(int count)
    {
        internal static readonly EncodedStoreRequest Clock =
            new() { Command = EncodedStoreCommand.Get, Key = RepositoryRevisionStore.ClockKey };
        internal EncodedStoreRequest Reservation { get; } =
            new() { Command = EncodedStoreCommand.ReserveRevisions, PageSize = count };

        private WireMessage? _clock;
        private WireMessage? _reservation;
        internal bool Claimed { get; private set; }
        internal bool HasUnclaimedReservation => _reservation is not null;

        internal bool CanPrepare(EncodedStoreRequest request, long id) =>
            id == 2 && request is { Command: EncodedStoreCommand.Changes, AfterKey: not null };

        internal void Remember(WireMessage clock, WireMessage reservation)
        {
            _clock = clock;
            _reservation = reservation;
        }

        internal WireMessage? Take(EncodedStoreRequest request)
        {
            if (_reservation is null) return null;
            if (request == Clock)
            {
                var prior = _clock;
                _clock = null;
                return prior;
            }
            if (request.Command == EncodedStoreCommand.ReserveRevisions)
            {
                if (request != Reservation)
                    throw new InvalidOperationException("The pending reservation belongs to a different insert batch.");
                var result = _reservation;
                // A reset or a replacement read can include the clock in a snapshot.
                _clock = _reservation = null;
                Claimed = result.Error == RemoteErrorCode.None;
                return result;
            }
            if (request.IsMutation)
                throw new InvalidOperationException("The prepared batch must claim its reservation before committing.");
            return null;
        }

        internal bool CanReleaseWith(EncodedStoreRequest request) =>
            Claimed && BatchCommitReceipt.Eligible(request) && request.Mutations!.Length == count;
    }

    private async ValueTask ReadInsertControlsAsync(InsertPipeline plan, WireMessage first,
        CancellationToken token)
    {
        // A provider can withdraw change tracking. Drain both controls so that
        // the ordinary full-snapshot fallback can still use this lease.
        if (first.Error is not (RemoteErrorCode.None or RemoteErrorCode.UnsupportedCapability))
        {
            // Never let a dependent error or an unread reply mask the first denial.
            BreakConnection();
            return;
        }
        var clock = ValidateReply(await ReadReplyAsync(_stream, Limits, Limits.MaximumFrameBytes, token,
            (int)EncodedStoreCommand.Get, dependent: false).ConfigureAwait(false),
            ++_correlationId, InsertPipeline.Clock, false, Limits);
        if (clock.Error != RemoteErrorCode.None)
        {
            BreakConnection();
            ThrowRemoteError(clock.Error);
        }
        var reservation = ValidateReply(await ReadReplyAsync(_stream, Limits, Math.Min(1024, Limits.MaximumFrameBytes),
            token, (int)EncodedStoreCommand.ReserveRevisions, dependent: false).ConfigureAwait(false),
            ++_correlationId, plan.Reservation, false, Limits);
        if (reservation.Error is not (RemoteErrorCode.None or RemoteErrorCode.UnsupportedCapability))
        {
            // A closed session must not turn a reservation refusal into an I/O
            // failure during the next page of a directory refresh.
            BreakConnection();
            ThrowRemoteError(reservation.Error);
        }
        plan.Remember(clock, reservation);
    }
}
