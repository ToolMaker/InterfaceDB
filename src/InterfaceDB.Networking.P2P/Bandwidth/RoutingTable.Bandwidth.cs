// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;

namespace InterfaceDB.Networking.P2P;

internal sealed partial class RoutingTable
{
    public RelaySession RegisterMeasured(NetworkNode node, IRouteParticipant participant,
        RelayBandwidthOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        node.Validate();
        if (node.Relay == RelayRole.None || node.SpareDownloadKbps == 0 || node.SpareUploadKbps == 0)
            throw new ArgumentException("A measured relay must volunteer and set both forwarding ceilings.", nameof(node));
        var meter = new RelayMeter(node.Id, node.SpareUploadKbps, node.SpareDownloadKbps,
            options ?? new(), clock.GetUtcNow());
        RegisterCore(node with { SpareUploadKbps = 0, SpareDownloadKbps = 0 }, participant, meter);
        return meter.Session;
    }

    public bool Report(RelaySession session, RelayTrafficWindow window)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(window);
        lock (_gate)
        {
            if (!_nodes.TryGetValue(session.NodeId, out var entry) || entry.Meter?.Session != session)
                return false;
            var now = clock.GetUtcNow();
            var expired = !entry.Fresh(now);
            var reserved = _capacity.Reserved(session.NodeId);
            var sample = entry.Meter.Apply(window, now, reserved.Upload, reserved.Download);
            if (sample is null) return false;
            var next = entry.Node with
            {
                SpareUploadKbps = sample.Upload.ForwardingKbps,
                SpareDownloadKbps = sample.Download.ForwardingKbps
            };

            var interrupted = entry.Node.SpareUploadKbps > 0 && entry.Node.SpareDownloadKbps > 0 &&
                (expired || next.SpareUploadKbps == 0 || next.SpareDownloadKbps == 0);
            if (next != entry.Node || interrupted)
            {
                _nodes[next.Id] = entry with
                {
                    Node = next,
                    LastInterruption = interrupted ? ++_interruption : entry.LastInterruption
                };
                if (expired && _capacity.Reserved(session.NodeId).Upload > 0)
                    Rebalance(next with { SpareUploadKbps = 0, SpareDownloadKbps = 0 });
                Rebalance(next);
            }
            return true;
        }
    }

    public RelayBandwidthStatus? Inspect(RelaySession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            if (!_nodes.TryGetValue(session.NodeId, out var entry) || entry.Meter?.Session != session) return null;
            var now = clock.GetUtcNow();
            if (!entry.Fresh(now) && _capacity.Reserved(session.NodeId).Upload > 0)
                Rebalance(entry.Node with { SpareUploadKbps = 0, SpareDownloadKbps = 0 });
            var reserved = _capacity.Reserved(session.NodeId);
            return entry.Meter.Inspect(now, reserved.Upload, reserved.Download);
        }
    }

    private void Rebalance(NetworkNode node)
    {
        foreach (var flow in _capacity.Excess(node).ToArray()) Failover(flow);
    }
}
