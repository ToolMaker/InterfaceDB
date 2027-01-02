// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using InterfaceDB.Networking.Routing.Groups;

namespace InterfaceDB.Networking.DynamicServers;

internal sealed record ServerDemand(ImmutableArray<string> Members, Rates Total, IReadOnlyDictionary<string, long> PerLink);

internal interface IServerDemandCalculator
{
    ServerDemand[] Calculate(MatchSnapshot frame);
}

/// <summary>Join players who can interact or who explicitly subscribe to each other.
/// Charge an ingress once per shared publication and egress once per recipient.</summary>
internal sealed class ServerDemandCalculator(IInteractionGrouper grouper, GroupingOptions options)
    : IServerDemandCalculator
{
    private sealed class Player(string id)
    {
        public string Root = id;
        public long Sent;
        public long Received;
    }

    public ServerDemand[] Calculate(MatchSnapshot frame)
    {
        var players = frame.PlayerIds.ToDictionary(id => id, id => new Player(id), StringComparer.Ordinal);
        string Root(string id)
        {
            while (players[id].Root != id)
            {
                players[id].Root = players[players[id].Root].Root;
                id = players[id].Root;
            }
            return id;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in grouper.Partition([.. frame.Players.Values.Select(p => p.Member)]))
        {
            if (group.IsDefaultOrEmpty) throw new InvalidOperationException("An interaction group cannot be empty.");
            foreach (var id in group)
            {
                if (!players.TryGetValue(id, out var player) || !seen.Add(id))
                    throw new InvalidOperationException("A group must contain distinct, known players.");
                player.Root = group[0];
            }
        }
        if (seen.Count != players.Count) throw new InvalidOperationException("The grouper omitted a player.");

        var shared = new HashSet<(string Source, string Stream, long Rate)>();
        foreach (var stream in frame.Streams.Values)
        {
            var flow = stream.Flow;
            players[Root(flow.Destination)].Root = Root(flow.Source);
            checked
            {
                players[flow.Destination].Received += stream.RequiredKbps;
                if (!stream.SharedPublication || shared.Add((flow.Source, flow.Stream, stream.RequiredKbps)))
                    players[flow.Source].Sent += stream.RequiredKbps;
            }
        }

        var result = new List<ServerDemand>();
        foreach (var group in frame.PlayerIds.GroupBy(Root, StringComparer.Ordinal))
        {
            var members = group.Order(StringComparer.Ordinal).ToImmutableArray();
            var minimum = checked(members.Length * options.RequiredKbpsPerMember);
            var upload = Math.Max(minimum, members.Sum(id => players[id].Received));
            var download = Math.Max(minimum, members.Sum(id => players[id].Sent));
            var links = members.ToDictionary(id => id, id => Math.Max(options.RequiredKbpsPerMember,
                Math.Max(players[id].Sent, players[id].Received)), StringComparer.Ordinal);
            result.Add(new(members, new(upload, download), links));
        }
        return [.. result];
    }
}
