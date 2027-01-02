// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Networking.Routing;

public static class StagedRouteTest
{
    /// <summary>Prepare downstream hops first, then test exactly that route. Only an acknowledgement
    /// from each expected participant for this version and attempt authorises the probe.</summary>
    public static async ValueTask<PathMeasurement?> TestAsync(this RouteStage stage, IRouteProbe probe,
        long requiredKbps, Func<string, IRouteParticipant> participants, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(participants);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requiredKbps);
        var route = stage.Route;
        for (var i = route.Nodes.Length - 1; i >= 0; i--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = route.Nodes[i];
            var ack = await participants(id).StageAsync(stage, cancellationToken).AsTask()
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            if (ack is null || ack.NodeId != id || ack.Version != route.Version || ack.Ticket != stage.Ticket)
                return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var sample = await probe.MeasureAsync(route, requiredKbps, cancellationToken).AsTask()
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return sample?.Usable(requiredKbps) == true ? sample : null;
    }
}
