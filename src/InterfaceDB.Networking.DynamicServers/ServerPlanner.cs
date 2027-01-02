// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Groups;

namespace InterfaceDB.Networking.DynamicServers;

internal interface IServerPlanner
{
    Allocation? Plan(long tick, ServerDemand[] demands, GroupPlan current,
        IReadOnlyDictionary<string, MeasuredSite> sites, CancellationToken cancellationToken);
}

/// <summary>Pack the most constrained groups first. Bounded backtracking lets a flexible
/// group give up its first choice so that another group can stay connected.</summary>
internal sealed class ServerPlanner(IHostSelectionPolicy policy, DynamicServerOptions options, TimeProvider clock)
    : IServerPlanner
{
    private sealed record Choice(ServerDemand Demand, GroupSession? Previous, HostCandidate[] Candidates)
    {
        public HashSet<string> Tried { get; } = new(StringComparer.Ordinal);
        public HostCandidate? Selected { get; set; }
    }

    public Allocation? Plan(long tick, ServerDemand[] demands, GroupPlan current,
        IReadOnlyDictionary<string, MeasuredSite> sites, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var previous = current.Sessions.ToDictionary(g => g.Members[0], StringComparer.Ordinal);
        var groups = new List<Choice>();
        foreach (var demand in demands)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidates = new List<HostCandidate>();
            foreach (var site in sites.Values)
            {
                if (site.ValidUntil <= now || !demand.Total.Fits(site.Available)) continue;
                LinkObservation? Read(string id) =>
                    site.Supports(id, demand.PerLink[id], now) ? site.Links[id] : null;

                var measured = HostCandidate.Measure(site.Id, demand.Members, Read);
                if (measured is not null)
                    candidates.Add(measured.ValidUntil > site.ValidUntil
                        ? measured with { ValidUntil = site.ValidUntil } : measured);
            }
            if (candidates.Count == 0) return null;
            var prior = previous.GetValueOrDefault(demand.Members[0]);
            if (prior is not null && !demand.Members.AsSpan().SequenceEqual(prior.Members.AsSpan())) prior = null;
            groups.Add(new(demand, prior, [.. candidates]));
        }

        var ordered = groups.OrderBy(g => g.Candidates.Length)
            .ThenByDescending(g => Math.Max(g.Demand.Total.Upload, g.Demand.Total.Download))
            .ThenBy(g => g.Demand.Members[0], StringComparer.Ordinal).ToArray();
        var free = sites.ToDictionary(pair => pair.Key, pair => pair.Value.Available, StringComparer.Ordinal);
        var depth = 0;
        var retries = 0;
        while (depth < ordered.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var group = ordered[depth];
            var choices = group.Candidates
                .Where(c => !group.Tried.Contains(c.HostId) && group.Demand.Total.Fits(free[c.HostId]))
                .Select(c =>
                {
                    var left = free[c.HostId] - group.Demand.Total;
                    return c with { RemainingKbps = Math.Min(left.Upload, left.Download) };
                }).ToImmutableArray();
            if (choices.IsEmpty)
            {
                if (depth == 0 || ++retries > options.MaximumPlacementAttempts) return null;
                group.Tried.Clear();
                var undo = ordered[--depth];
                var site = undo.Selected!.HostId;
                free[site] += undo.Demand.Total;
                undo.Selected = null;
                continue;
            }

            var id = policy.Select(group.Demand.Members, choices, group.Previous, tick);
            group.Selected = choices.FirstOrDefault(c => c.HostId == id)
                ?? throw new InvalidOperationException("The placement policy selected an ineligible site.");
            group.Tried.Add(id);
            free[id] -= group.Demand.Total;
            depth++;
        }

        var sessions = ImmutableArray.CreateBuilder<GroupSession>(ordered.Length);
        var usage = new Dictionary<string, Rates>(StringComparer.Ordinal);
        var membership = new Dictionary<string, GroupSession>(StringComparer.Ordinal);
        foreach (var group in ordered)
        {
            var best = group.Selected!;
            var prior = group.Previous;
            var keep = prior is not null && prior.HostId == best.HostId && prior.ValidUntil > now;
            var session = new GroupSession(keep ? prior!.Id : Guid.NewGuid(), keep ? prior!.StartedAtTick : tick,
                best.HostId, group.Demand.Members, best.Delay, best.ValidUntil)
            {
                ServerLeaseId = keep ? prior!.ServerLeaseId : null
            };
            sessions.Add(session);
            usage[best.HostId] = usage.GetValueOrDefault(best.HostId) + group.Demand.Total;
            foreach (var id in session.Members) membership.Add(id, session);
        }
        var links = demands.SelectMany(d => d.PerLink).ToDictionary(StringComparer.Ordinal);
        return new(new(tick, sessions.MoveToImmutable()), usage, membership, links);
    }
}
