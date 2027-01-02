// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Groups;

namespace InterfaceDB.Networking.P2P.Groups;

internal sealed class GroupPlanner(IInteractionGrouper grouper, IHostSelectionPolicy selection,
    GroupingOptions options, TimeProvider clock)
    : IGroupPlanner
{
    public GroupPlan? Plan(GroupFrame frame, GroupPlan current)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentOutOfRangeException.ThrowIfNegative(frame.Tick);
        if (frame.Members.IsDefault || frame.Observations.IsDefault)
            throw new ArgumentException("Supply both membership and measurements.", nameof(frame));

        var remaining = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in frame.Members)
        {
            ArgumentNullException.ThrowIfNull(member);
            ArgumentException.ThrowIfNullOrWhiteSpace(member.Id);
            if (!remaining.Add(member.Id)) throw new ArgumentException("Duplicate member.", nameof(frame));
        }

        // Look up only hosts with an actual observation for this member. No all-pairs network scan.
        var observations = new Dictionary<string, Dictionary<string, LinkObservation>>(StringComparer.Ordinal);
        var now = clock.GetUtcNow();
        foreach (var sample in frame.Observations)
        {
            ArgumentNullException.ThrowIfNull(sample);
            ArgumentException.ThrowIfNullOrWhiteSpace(sample.Source);
            ArgumentException.ThrowIfNullOrWhiteSpace(sample.Destination);
            ArgumentNullException.ThrowIfNull(sample.Path);
            if (!remaining.Contains(sample.Source) || sample.ValidUntil <= now ||
                !sample.Path.Usable(options.RequiredKbpsPerMember)) continue;
            if (!observations.TryGetValue(sample.Source, out var hosts))
                observations[sample.Source] = hosts = new(StringComparer.Ordinal);
            if (!hosts.TryAdd(sample.Destination, sample))
                throw new ArgumentException("Supply just one reading per member and host.", nameof(frame));
        }

        var existing = current.Sessions.ToDictionary(s => s.Members[0], StringComparer.Ordinal);
        var sessions = ImmutableArray.CreateBuilder<GroupSession>();
        foreach (var group in grouper.Partition(frame.Members))
        {
            if (group.IsDefaultOrEmpty || group.Any(id => !remaining.Remove(id)))
                throw new InvalidOperationException("Every group must contain unique members of the frame.");
            var members = group.Order(StringComparer.Ordinal).ToImmutableArray();
            if (!existing.TryGetValue(members[0], out var prior) ||
                !prior.Members.AsSpan().SequenceEqual(members.AsSpan())) prior = null;
            if (!observations.TryGetValue(members[0], out var choices)) return null;

            var available = choices.Keys.Select(host => HostCandidate.Measure(host, members,
                member => observations.GetValueOrDefault(member)?.GetValueOrDefault(host)))
                .OfType<HostCandidate>().ToImmutableArray();
            if (available.IsEmpty) return null;
            var selected = selection.Select(members, available, prior, frame.Tick);
            var best = available.FirstOrDefault(candidate => candidate.HostId == selected)
                ?? throw new InvalidOperationException("The placement policy selected an unmeasured host.");
            var keep = prior != null && best.HostId == prior.HostId;
            sessions.Add(new(keep ? prior!.Id : Guid.NewGuid(), keep ? prior!.StartedAtTick : frame.Tick,
                best.HostId, members, best.Delay, best.ValidUntil));
        }
        if (remaining.Count != 0) throw new InvalidOperationException("The grouper omitted members.");
        return new(frame.Tick, sessions.ToImmutable());
    }
}
