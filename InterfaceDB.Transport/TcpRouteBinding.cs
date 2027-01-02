// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Frozen;
using System.Net;
using InterfaceDB.Networking.Routing;

namespace InterfaceDB.Networking.Tcp;

/// <summary>Opt-in route lookup for a single logical TCP destination. Each permitted relay
/// must already forward an opaque byte stream to this same service. The route cannot
/// supply an arbitrary host name, change the TLS target or replay an operation.</summary>
public sealed record TcpRouteBinding
{
    private readonly FrozenDictionary<string, DnsEndPoint> _relays;

    public TcpRouteBinding(NetworkFlow flow, IReadOnlyDictionary<string, DnsEndPoint> relays)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(relays);
        Flow = flow;
        _relays = relays.ToFrozenDictionary(StringComparer.Ordinal);
        foreach (var (id, endpoint) in _relays)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ArgumentNullException.ThrowIfNull(endpoint);
            ArgumentException.ThrowIfNullOrWhiteSpace(endpoint.Host);
            ArgumentOutOfRangeException.ThrowIfZero(endpoint.Port);
        }
    }

    public NetworkFlow Flow { get; }

    /// <summary>Borrowed. AddTcpRepository supplies this through DI when omitted.
    /// Lower-level callers must supply their manager explicitly.</summary>
    public INetworkManager? Manager { get; init; }

    /// <summary>Check whether an approved endpoint exists before probing a candidate.</summary>
    public bool Supports(NetworkRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        return route.Flow == Flow && (route.IsDirect || route.Nodes.Length == 3 && _relays.ContainsKey(route.NextHop));
    }

    internal (string Host, int Port) Resolve(string host, int port)
    {
        var manager = Manager ?? throw new InvalidOperationException("TCP routing requires a network manager.");
        var route = manager.GetRoute(Flow)
            ?? throw new InvalidOperationException("No validated route is available for this connection.");
        if (route.Flow != Flow) throw new InvalidOperationException("The route belongs to a different stream.");
        if (route.IsDirect) return (host, port);
        if (route.Nodes.Length != 3 || !_relays.TryGetValue(route.NextHop, out var relay))
            throw new InvalidOperationException("This connection requires a single approved TCP relay.");
        return (relay.Host, relay.Port);
    }
}
