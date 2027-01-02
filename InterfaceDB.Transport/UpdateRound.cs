// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Networking.Tcp;

/// <summary>One existing key, one ordinary revision, one replacement. The caller
/// owns the enclosing lease until CommitAsync settles or the attempt is abandoned.</summary>
internal interface IConcurrentUpdate : IDisposable
{
    string Key { get; }
    long Reserve(long first);
    ValueTask<EncodedStoreResponse> CommitAsync(PreparedUpdate update);
}

internal sealed record PreparedUpdate(IEncodedEnvelopeStore Store, EncodedMutation Mutation, long Revision,
    long Growth, long Headroom, TransportLimits Limits, CancellationToken Deadline, UpdateDispatch Dispatch);

internal sealed record UpdateDispatch(IDatabaseTelemetry? Telemetry, CancellationToken Shutdown, TimeSpan MaximumDuration,
    TimeProvider Time, DateTimeOffset ExpiresAt, Func<CancellationToken, ValueTask<bool>> Authorize)
{
    internal bool Expired => Time.GetUtcNow() >= ExpiresAt || Shutdown.IsCancellationRequested;
}

internal sealed class UpdateRound
{
    // A round groups atomic mutations within one live lease. Its durability is
    // negotiated separately. Only a durable session may request a cursor receipt.
    internal const EncodedStoreCapabilities RequiredOperations =
        BatchCommitReceipt.Required & ~EncodedStoreCapabilities.DurableCommits;

    private readonly object _gate = new();
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
    private readonly List<Submission> _pending = [];
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _preparing;
    private long _last;
    private bool _sealed;

    private sealed class Submission(PreparedUpdate update)
    {
        internal PreparedUpdate Update => update;
        internal long QueuedAt { get; } = TcpPhaseTrace.Log.Start();
        internal TaskCompletionSource<EncodedStoreResponse> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool Expired()
        {
            if (!Update.Deadline.IsCancellationRequested && !Update.Dispatch.Expired) return false;
            Result.TrySetException(new UpdateRefusedException(RemoteErrorCode.DeadlineExceeded));
            return true;
        }
    }

    internal IConcurrentUpdate? TryJoin(string key)
    {
        lock (_gate)
        {
            if (_sealed || !_keys.Add(key)) return null;
            _preparing++;
            return new Participant(this, key);
        }
    }

    private sealed class Participant(UpdateRound owner, string key) : IConcurrentUpdate
    {
        private readonly long _started = TcpPhaseTrace.Log.Start();
        private bool _finished;
        public string Key => key;

        public long Reserve(long first)
        {
            lock (owner._gate)
                return owner._last = Math.Max(first, checked(owner._last + 1));
        }

        public ValueTask<EncodedStoreResponse> CommitAsync(PreparedUpdate update)
        {
            if (_started != 0) TcpPhaseTrace.Log.UpdatePreparation(Stopwatch.GetElapsedTime(_started).Ticks);
            var item = new Submission(update);
            bool leader;
            lock (owner._gate)
            {
                if (_finished) throw new InvalidOperationException("An update lease accepts a single replacement.");
                _finished = true;
                leader = owner._pending.Count == 0;
                owner._pending.Add(item);
                owner.FinishPreparing();
            }
            return leader ? owner.CommitRoundAsync(item) : new(item.Result.Task);
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_finished) return;
                _finished = true;
                owner.FinishPreparing();
            }
        }
    }

    // Seal at the first submission or withdrawal. A failed revision check,
    // disconnect or cancellation must also release the remaining participants.
    private void FinishPreparing()
    {
        _sealed = true;
        if (--_preparing == 0) _ready.TrySetResult();
    }

    private async ValueTask<EncodedStoreResponse> CommitRoundAsync(Submission leader)
    {
        try
        {
            await _ready.Task.ConfigureAwait(false);
            if (TcpPhaseTrace.Log.IsEnabled())
            {
                long now = Stopwatch.GetTimestamp();
                foreach (var item in _pending)
                    if (item.QueuedAt != 0)
                        TcpPhaseTrace.Log.UpdateQueue(Stopwatch.GetElapsedTime(item.QueuedAt, now).Ticks, _pending.Count);
            }
            _pending.Sort(static (left, right) => left.Update.Revision.CompareTo(right.Update.Revision));
            await CommitAsync(_pending, 0).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // A generic failure can mean that storage already committed. Never
            // replay it. Only unresolved members have an uncertain outcome.
            foreach (var member in _pending) member.Result.TrySetException(error);
        }
        return await leader.Result.Task.ConfigureAwait(false);
    }

    private static async ValueTask<long> CommitAsync(List<Submission> candidates, long priorGrowth)
    {
        // The first authorization may have aged while other clients prepared.
        // Check every permission again and then test all lifetimes together.
        var authorized = new List<Submission>(candidates.Count);
        foreach (var item in candidates)
        {
            var update = item.Update;
            if (item.Expired()) continue;
            if (await update.Dispatch.Authorize(update.Deadline).ConfigureAwait(false))
                authorized.Add(item);
            else if (!item.Expired())
                item.Result.TrySetException(new UpdateRefusedException(RemoteErrorCode.Unauthorized));
        }
        var approved = new List<Submission>(authorized.Count);
        long growth = priorGrowth;
        foreach (var item in authorized)
        {
            var update = item.Update;
            if (item.Expired()) continue;
            if (growth > update.Headroom)
            {
                item.Result.TrySetException(new EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded,
                    "The write would exceed the repository snapshot limit."));
                continue;
            }
            growth = checked(growth + update.Growth);
            approved.Add(item);
        }
        if (approved.Count == 0) return priorGrowth;

        var batch = new EncodedMutation[approved.Count + 1];
        for (int i = 0; i < approved.Count; i++) batch[i] = approved[i].Update.Mutation;
        batch[^1] = new(RepositoryRevisionStore.ClockKey, RepositoryRevisionStore.EncodeClock(approved[^1].Update.Revision));
        try
        {
            // Check aggregate size before invoking storage. Each member also
            // passed its individual frame, authorization and capacity checks.
            var size = TransportValidation.MeasureBatch(batch);
            foreach (var member in approved) size.Check(member.Update.Limits);
            await DispatchAsync(approved[0].Update, batch).ConfigureAwait(false);
            foreach (var member in approved) member.Result.TrySetResult(new() { AffectedCount = 1 });
            return growth;
        }
        catch (EncodedStoreRequestRejectedException rejection)
        {
            if (approved.Count == 1)
            {
                approved[0].Result.TrySetException(rejection);
                return priorGrowth;
            }
            // A provider explicitly proved that nothing was written. Preserve
            // revision order, recheck remaining budgets and isolate the offender.
            foreach (var member in approved)
                priorGrowth = await CommitAsync([member], priorGrowth).ConfigureAwait(false);
            return priorGrowth;
        }
    }

    private static async ValueTask DispatchAsync(PreparedUpdate first, EncodedMutation[] batch)
    {
        // A caller losing its connection cannot cancel another caller's durable write.
        // The whole dispatch has a host deadline and still observes host shutdown.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(first.Dispatch.Shutdown);
        timeout.CancelAfter(first.Dispatch.MaximumDuration);
        var timing = DatabaseTelemetryScope.Start(first.Dispatch.Telemetry, DatabaseComponent.TcpHost, DatabaseOperation.Transaction);
        try
        {
            var result = await first.Store.ExecuteAsync(new()
            {
                Command = EncodedStoreCommand.ApplyBatch, Mutations = batch
            }, timeout.Token).ConfigureAwait(false);
            if (result.AffectedCount != batch.Length) throw new IOException("Unexpected durable update count.");
            var bytes = batch.Sum(static item => item.Payload!.LongLength);
            if (TcpPhaseTrace.Log.IsEnabled()) TcpPhaseTrace.Log.UpdateDispatch(batch.Length - 1, bytes);
            timing.Complete(bytes);
        }
        catch (Exception ex)
        {
            timing.Fail(ex, ex is EncodedStoreRequestRejectedException ? DatabaseError.InvalidInput : DatabaseError.OutcomeUnknown);
            throw;
        }
    }
}

/// <summary>Only used by the host before dispatch. Provider faults after dispatch
/// must retain uncertain-outcome handling even if they mention authorization.</summary>
internal sealed class UpdateRefusedException(RemoteErrorCode code)
    : RemoteStoreException(code, "The update lease is no longer valid.");
