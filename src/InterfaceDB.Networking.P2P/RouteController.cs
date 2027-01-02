// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using System.Net.Sockets;
using InterfaceDB.Networking.Routing;

namespace InterfaceDB.Networking.P2P;

internal sealed class RouteController(IRouteStore table, IRouteProbe probe, IPathDiscovery discovery,
    RoutingOptions options, TimeProvider clock) : IRouteController
{
    private long _version;
    private int _running;

    public RoutingStatus Inspect(NetworkFlow flow) => table.Inspect(flow);
    public bool ReportFailure(NetworkFlow flow, long version) => table.ReportFailure(flow, version);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("The adaptive routing loop is already running.");
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (options.MaximumParallelFlows == 1)
                await RunLaneAsync(null, 1, stop).ConfigureAwait(false);
            else
            {
                // A long sweep of slow background subscriptions cannot postpone the next
                // interactive sweep. Keep the two lanes within the configured total.
                var background = Math.Max(1, options.MaximumParallelFlows / 4);
                await Task.WhenAll(
                    RunLaneAsync(false, options.MaximumParallelFlows - background, stop),
                    RunLaneAsync(true, background, stop)).ConfigureAwait(false);
            }
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private async Task RunLaneAsync(bool? background, int parallelism, CancellationTokenSource stop)
    {
        try
        {
            using var timer = new PeriodicTimer(options.RefreshInterval, clock);
            do
            {
                await SweepAsync(background, parallelism, stop.Token).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false));
        }
        finally { await stop.CancelAsync().ConfigureAwait(false); }
    }

    public Task RefreshAllAsync(CancellationToken cancellationToken = default) =>
        SweepAsync(null, options.MaximumParallelFlows, cancellationToken);

    private Task SweepAsync(bool? background, int parallelism, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Parallel.ForEachAsync(table.Flows(background), new ParallelOptions
        {
            CancellationToken = token,
            MaxDegreeOfParallelism = parallelism
        }, RefreshAsync);
    }

    public async ValueTask RefreshAsync(NetworkFlow flow, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(flow);
        cancellationToken.ThrowIfCancellationRequested();
        var plan = table.Begin(flow);
        if (plan is null) return;
        try
        {
            var candidates = Candidates(plan);
            var results = await Task.WhenAll(candidates.Select(route =>
                ValidateAsync(plan, route, cancellationToken))).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            table.Commit(plan, results.OfType<RouteValidation>().ToArray());
        }
        finally { table.End(plan); }
    }

    private List<NetworkRoute> Candidates(RefreshPlan plan)
    {
        var request = plan.Owner.Request;
        var flow = request.Flow;
        var known = new[] { plan.Active, plan.Fallback, plan.Challenger };
        var candidates = new List<NetworkRoute>(options.MaximumPathsPerRefresh);

        void Add(ImmutableArray<string> relays)
        {
            if (relays.IsDefault || (request.RequireRelay && relays.IsEmpty) || relays.Length > PathRules.MaximumRelays ||
                relays.Any(id => string.IsNullOrWhiteSpace(id) || id == flow.Source ||
                                 id == flow.Destination || !plan.Nodes.ContainsKey(id)) ||
                relays.Distinct(StringComparer.Ordinal).Count() != relays.Length) return;
            bool Matches(NetworkRoute route) => RelayCapacity.Relays(route).SequenceEqual(relays.AsSpan());
            if (candidates.Any(Matches)) return;
            var existing = known.FirstOrDefault(route => route != null && Matches(route));
            candidates.Add(existing ?? new NetworkRoute(flow, Interlocked.Increment(ref _version), relays));
        }

        Add([]);
        var relays = plan.Nodes.Values.Select(n => n.Node)
            .Where(n => n.Id != flow.Source && n.Id != flow.Destination).ToArray();
        var alternatives = discovery.Discover(request, plan.Nodes[flow.Source].Node,
            plan.Nodes[flow.Destination].Node, relays).ToArray();
        // Expiring a discovery hint does not invalidate a working path. Eligibility and a new
        // full-path measurement still apply to every retained candidate.
        foreach (var route in known)
            if (route is { IsDirect: false }) Add(route.Nodes[1..^1]);
        // Rotate the remaining probe slots. A busy region must not hide other paths indefinitely.
        for (var i = 0; i < alternatives.Length && candidates.Count < options.MaximumPathsPerRefresh; i++)
            Add(alternatives[(int)((plan.Cursor + i) % alternatives.Length)]);
        return candidates;
    }

    private async Task<RouteValidation?> ValidateAsync(RefreshPlan plan, NetworkRoute route, CancellationToken token)
    {
        var until = clock.GetUtcNow() + options.ValidationLifetime;
        var stage = new RouteStage(route, Guid.NewGuid(), until + options.DrainTime);
        using var timeout = new CancellationTokenSource(options.ProbeTimeout, clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        var ct = deadline.Token;
        try
        {
            var request = plan.Owner.Request;
            var sample = await stage.TestAsync(probe, request.RequiredKbps, id => plan.Nodes[id].Participant, ct)
                .ConfigureAwait(false);
            if (sample is null) return null;
            var score = plan.Owner.Policy.Score(request, sample);
            return double.IsFinite(score) && score >= 0 ? new(route, sample, until, score) : null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is TimeoutException or IOException or SocketException or HttpRequestException)
        {
            return null;
        }
    }
}
