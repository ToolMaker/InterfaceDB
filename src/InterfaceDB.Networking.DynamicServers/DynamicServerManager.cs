// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Collections.Immutable;
using InterfaceDB.Networking.Routing.Groups;

namespace InterfaceDB.Networking.DynamicServers;

internal sealed class DynamicServerManager(IServerFleet fleet, IServerDemandCalculator calculator,
    IServerPlanner planner, IServerRouteTester tester, IServerDirectory directory, IGroupHandover handover,
    DynamicServerOptions options, TimeProvider clock) : IDynamicServerManager, IAsyncDisposable
{
    private readonly SemaphoreSlim _serial = new(1, 1);
    private long _lastTick = -1;
    private int _running;
    private bool _disposed;

    public GroupPlan Current => directory.Current.Allocation.Groups;
    public ImmutableArray<ServerStatus> Inspect() => fleet.Inspect();

    public async Task RunAsync(IServerFrameSource frames, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("The dynamic server manager is already monitoring this match.");
        try
        {
            using var timer = new PeriodicTimer(options.PollInterval, clock);
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                var frame = await frames.ReadAsync(cancellationToken).ConfigureAwait(false);
                await ReconcileAsync(frame, cancellationToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    public async ValueTask<GroupUpdate> ReconcileAsync(ServerFrame frame, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentOutOfRangeException.ThrowIfNegative(frame.Tick);
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var current = handover.Current;
            if (frame.Tick <= current.Tick || frame.Tick < _lastTick) return GroupUpdate.Superseded;
            var snapshot = new MatchSnapshot(frame, fleet.SiteIds);
            var demands = calculator.Calculate(snapshot);
            _lastTick = frame.Tick;
            directory.Withdraw(r => !snapshot.StillSubscribed(r));
            try
            {
                var sites = await fleet.ObserveAsync(snapshot, cancellationToken).ConfigureAwait(false);
                return await PlaceAsync(snapshot, demands, current, sites, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // New instances that failed readiness or transfer are never owners. Even a
                // cancelled reconciliation must release them without dropping the incumbent.
                await fleet.FinishAsync(directory.Current.Allocation).ConfigureAwait(false);
            }
        }
        finally { _serial.Release(); }
    }

    private async ValueTask<GroupUpdate> PlaceAsync(MatchSnapshot frame, ServerDemand[] demands,
        GroupPlan current, Dictionary<string, MeasuredSite> sites, CancellationToken cancellationToken)
    {
        var clients = frame.Players.Values.Select(p => p.Participant).ToHashSet(ReferenceEqualityComparer.Instance);
        for (var attempt = 0; attempt < options.MaximumPlacementAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var proposed = planner.Plan(frame.Tick, demands, current, sites, cancellationToken);
            if (proposed is null) return attempt == 0 ? GroupUpdate.Unmeasured : GroupUpdate.Rejected;

            var instances = new ConcurrentDictionary<string, ServerActivation>(StringComparer.Ordinal);
            await Parallel.ForEachAsync(proposed.Usage.Keys, new ParallelOptions
            {
                MaxDegreeOfParallelism = options.MaximumParallelProbes,
                CancellationToken = cancellationToken
            }, async (id, ct) =>
            {
                var active = await fleet.EnsureAsync(id, ct).ConfigureAwait(false);
                if (active is not null && !clients.Contains(active.Participant)) instances.TryAdd(id, active);
            }).ConfigureAwait(false);
            if (instances.Count != proposed.Usage.Count)
            {
                foreach (var id in proposed.Usage.Keys)
                    if (!instances.ContainsKey(id))
                    {
                        sites.Remove(id);
                        directory.Withdraw(r => r.Route.NextHop == id);
                    }
                continue;
            }

            proposed = proposed.Bind(instances);
            var tested = await tester.TestAsync(frame, proposed, instances, cancellationToken).ConfigureAwait(false);
            if (tested.Rejected.Count > 0)
            {
                // A bad client-to-site path need not disqualify the site for everyone else.
                foreach (var rejected in tested.Rejected.GroupBy(f => proposed.Membership[f.Source].HostId))
                {
                    var measured = sites[rejected.Key];
                    var links = measured.Links.ToDictionary();
                    foreach (var flow in rejected) links.Remove(flow.Source);
                    sites[rejected.Key] = measured with { Links = links };
                }
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            if (proposed.Groups.Sessions.Any(g => g.ValidUntil <= now) ||
                tested.Routes.Values.Any(r => r.ValidUntil <= now))
                return GroupUpdate.Unmeasured;

            // The handover owns the commit point. Once it returns success, publish even if
            // shutdown raced with that success. Never replay a state transfer on our own.
            if (!await handover.TryCommitAsync(current, proposed.Groups, cancellationToken).ConfigureAwait(false))
                return GroupUpdate.Rejected;
            directory.Publish(new(proposed, tested.Routes));
            return GroupUpdate.Applied;
        }
        return GroupUpdate.Rejected;
    }

    public async ValueTask DisposeAsync()
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            directory.Publish(PublishedNetwork.Empty);
            await fleet.CloseAsync().ConfigureAwait(false);
            _disposed = true;
        }
        finally { _serial.Release(); }
    }
}
