// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;

namespace InterfaceDB.Networking.Routing;

/// <summary>Immutable ordered path including the original sender and final recipient.
/// A sender must retain the same snapshot for the entire operation.</summary>
public sealed class NetworkRoute
{
    public NetworkRoute(NetworkFlow flow, long version = 0, IEnumerable<string>? relays = null)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentOutOfRangeException.ThrowIfNegative(version);
        Flow = flow;
        Version = version;
        Nodes = [flow.Source, .. relays ?? [], flow.Destination];
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in Nodes)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(node);
            if (!visited.Add(node))
                throw new ArgumentException("A route cannot visit the same node twice.", nameof(relays));
        }
    }

    public NetworkFlow Flow { get; }
    public long Version { get; }
    public ImmutableArray<string> Nodes { get; }
    public bool IsDirect => Nodes.Length == 2;
    public string NextHop => Nodes[1];
}
