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

internal readonly record struct Rates(long Upload, long Download)
{
    public bool Fits(Rates available) => Upload <= available.Upload && Download <= available.Download;
    public static Rates operator +(Rates a, Rates b) => new(checked(a.Upload + b.Upload), checked(a.Download + b.Download));
    public static Rates operator -(Rates a, Rates b) => new(a.Upload - b.Upload, a.Download - b.Download);
}

internal sealed record MeasuredSite(string Id, Rates Available, DateTimeOffset ValidUntil,
    IReadOnlyDictionary<string, LinkObservation> Links)
{
    public bool Supports(string member, long rate, DateTimeOffset now) =>
        Links.TryGetValue(member, out var link) && link.ValidUntil > now && link.Path.Usable(rate);
}

internal sealed record Allocation(GroupPlan Groups, IReadOnlyDictionary<string, Rates> Usage,
    IReadOnlyDictionary<string, GroupSession> Membership, IReadOnlyDictionary<string, long> LinkDemand)
{
    public Allocation Bind(IReadOnlyDictionary<string, ServerActivation> instances)
    {
        var bound = Groups.Sessions.Select(session =>
        {
            var lease = instances[session.HostId].LeaseId;
            if (session.ServerLeaseId is { } previous && lease != previous)
                return session with { Id = Guid.NewGuid(), StartedAtTick = Groups.Tick, ServerLeaseId = lease };
            return session with { ServerLeaseId = lease };
        }).ToImmutableArray();
        return new(Groups with { Sessions = bound }, Usage,
            bound.SelectMany(s => s.Members.Select(m => (Member: m, Session: s)))
                .ToDictionary(item => item.Member, item => item.Session, StringComparer.Ordinal), LinkDemand);
    }
}

internal sealed record PreparedRoute(ServerStream Stream, NetworkRoute Route, Guid Lease,
    IRouteParticipant Sender, IRouteParticipant Receiver, DateTimeOffset TestedUntil, DateTimeOffset ValidUntil);

internal sealed record PublishedNetwork(Allocation Allocation, IReadOnlyDictionary<NetworkFlow, PreparedRoute> Routes)
{
    public static PublishedNetwork Empty { get; } = new(new(GroupPlan.Empty,
        new Dictionary<string, Rates>(), new Dictionary<string, GroupSession>(), new Dictionary<string, long>()),
        new Dictionary<NetworkFlow, PreparedRoute>());
}

internal sealed class MatchSnapshot
{
    public long Tick { get; }
    public Dictionary<string, ServerPlayer> Players { get; } = new(StringComparer.Ordinal);
    public Dictionary<NetworkFlow, ServerStream> Streams { get; } = [];
    public ImmutableArray<string> PlayerIds { get; }

    public MatchSnapshot(ServerFrame frame, IReadOnlySet<string> approvedSites)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentOutOfRangeException.ThrowIfNegative(frame.Tick);
        if (frame.Players.IsDefault || frame.Streams.IsDefault)
            throw new ArgumentException("Supply the complete player and stream lists.", nameof(frame));
        Tick = frame.Tick;
        foreach (var player in frame.Players)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(player.Member);
            ArgumentNullException.ThrowIfNull(player.Participant);
            ArgumentException.ThrowIfNullOrWhiteSpace(player.Member.Id);
            if (approvedSites.Contains(player.Member.Id) || !Players.TryAdd(player.Member.Id, player))
                throw new ArgumentException("Player IDs must be distinct and separate from all configured sites.", nameof(frame));
        }
        PlayerIds = [.. Players.Keys];
        foreach (var stream in frame.Streams)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(stream.Flow);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stream.RequiredKbps);
            if (!Players.ContainsKey(stream.Flow.Source) || !Players.ContainsKey(stream.Flow.Destination) ||
                !Streams.TryAdd(stream.Flow, stream))
                throw new ArgumentException("Each subscription must be unique and connect two current players.", nameof(frame));
        }
    }

    public bool StillSubscribed(PreparedRoute route) =>
        Streams.TryGetValue(route.Stream.Flow, out var stream) && stream == route.Stream &&
        ReferenceEquals(Players[stream.Flow.Source].Participant, route.Sender) &&
        ReferenceEquals(Players[stream.Flow.Destination].Participant, route.Receiver);
}
