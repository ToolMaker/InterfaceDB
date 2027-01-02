// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Networking.Routing;

namespace InterfaceDB.Networking.DynamicServers;

internal sealed record TestedRoutes(IReadOnlyDictionary<NetworkFlow, PreparedRoute> Routes,
    IReadOnlyCollection<NetworkFlow> Rejected);

internal interface IServerRouteTester
{
    Task<TestedRoutes> TestAsync(MatchSnapshot frame, Allocation proposed,
        IReadOnlyDictionary<string, ServerActivation> instances, CancellationToken cancellationToken);
}

internal sealed class ServerRouteTester(IServerDirectory directory, IRouteProbe probe,
    IShellOperations operations, TimeProvider clock, DynamicServerOptions options) : IServerRouteTester
{
    // Distinct across match scopes in one process. Remote tables must be scoped to the
    // lifetime of the authority, including a restart of the manager.
    private static long _version;

    public async Task<TestedRoutes> TestAsync(MatchSnapshot frame, Allocation proposed,
        IReadOnlyDictionary<string, ServerActivation> instances, CancellationToken cancellationToken)
    {
        var previous = directory.Current;
        var results = new ConcurrentDictionary<NetworkFlow, PreparedRoute>();
        var rejected = new ConcurrentBag<NetworkFlow>();
        await Parallel.ForEachAsync(frame.Streams.Values, new ParallelOptions
        {
            MaxDegreeOfParallelism = options.MaximumParallelProbes,
            CancellationToken = cancellationToken
        }, async (stream, ct) =>
        {
            var flow = stream.Flow;
            var group = proposed.Membership[flow.Source];
            if (proposed.Membership[flow.Destination] != group)
                throw new InvalidOperationException("A server stream requires a common host.");
            var host = instances[group.HostId];
            var sender = frame.Players[flow.Source].Participant;
            var receiver = frame.Players[flow.Destination].Participant;
            var now = clock.GetUtcNow();
            var active = previous.Routes.GetValueOrDefault(flow);
            var same = active is not null && active.Lease == host.LeaseId && active.ValidUntil > now &&
                previous.Allocation.Membership[flow.Source].Id == group.Id && frame.StillSubscribed(active);
            var route = same ? active!.Route :
                new NetworkRoute(flow, Interlocked.Increment(ref _version), [group.HostId]);
            var testedUntil = same ? active!.TestedUntil : DateTimeOffset.MinValue;
            if (testedUntil <= now + options.PollInterval)
            {
                testedUntil = now + options.RouteValidationLifetime;
                var stage = new RouteStage(route, Guid.NewGuid(), testedUntil + options.DrainTime);
                IRouteParticipant Participant(string id) => id == group.HostId ? host.Participant :
                    id == flow.Source ? sender : receiver;
                var result = await operations.AttemptAsync(token =>
                    stage.TestAsync(probe, stream.RequiredKbps, Participant, token), ct).ConfigureAwait(false);
                if (result is null || result.RoundTripTime > options.MaximumRouteRtt)
                {
                    rejected.Add(flow);
                    if (active is not null && active.Lease == host.LeaseId)
                        directory.Withdraw(r => ReferenceEquals(r, active));
                    return;
                }
            }
            results[flow] = new(stream, route, host.LeaseId, sender, receiver, testedUntil,
                group.ValidUntil < testedUntil ? group.ValidUntil : testedUntil);
        }).ConfigureAwait(false);
        return new(results, rejected);
    }
}
