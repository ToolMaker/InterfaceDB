<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.Networking.P2P

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

**Preview.25**

Rebuild peer routing with the matching networking contracts and AddInterfaceDbP2PNetworking registration.

Route traffic through participating peers, select hubs using measured paths and maintain backup routes for InterfaceDB network sessions.

```powershell
dotnet add package InterfaceDB.Networking.P2P --version 1.0.0-preview.25
```

The package uses the shared `InterfaceDB.Networking` library and its matching core dependency. A player may volunteer as a temporary forwarding hub. Each stream must opt in to peer routing. For deployments that exclude client hubs, choose `InterfaceDB.Networking.DynamicServers`.

## Choose a manager

For direct delivery, use `services.AddInterfaceDbNetworking()` from `InterfaceDB.Networking.Routing` in the core package. It supplies `INetworkManager` and starts no network activity.

For peer-to-peer routing, install `InterfaceDB.Networking.P2P` and provide a probe for your approved transport. These examples use the Microsoft dependency injection container.

```csharp
using InterfaceDB.Networking.P2P;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;
using Microsoft.Extensions.DependencyInjection;

static ServiceProvider Configure(IRouteProbe probe)
{
    var services = new ServiceCollection();
    services.AddSingleton<IRouteProbe>(probe);
    services.AddInterfaceDbP2PNetworking();
    return services.BuildServiceProvider();
}
```

A probe must test the proposed path end to end under a representative load. Return `null` for failed delivery. Alternatively, register `IProbeChannel` to use the supplied three-echo sampler. It checks the nonce, measures elapsed time locally and accepts capacity and cost from the channel. With neither registration, an attempted probe reports a configuration error. No address is inferred from a node ID.

## Track a stream

```csharp
static async Task<NetworkRoute?> SelectAsync(IServiceProvider services,
    IRouteParticipant sender, IRouteParticipant relay, IRouteParticipant destination,
    CancellationToken stop)
{
    var topology = services.GetRequiredService<INetworkTopology>();
    topology.Register(new("a"), sender);
    topology.Register(new("b"), destination);
    topology.Register(new("edge")
    {
        Relay = RelayRole.Infrastructure,
        SpareUploadKbps = 4000, SpareDownloadKbps = 5000
    }, relay);

    var flow = new NetworkFlow("a", "b", "live");
    topology.Track(new(flow)
    {
        Policy = RoutingPolicies.RealTime, RequiredKbps = 100,
        TargetRtt = TimeSpan.FromMilliseconds(40)
    });
    await services.GetRequiredService<IRouteController>().RefreshAsync(flow, stop);
    return services.GetRequiredService<INetworkManager>().GetRoute(flow);
}
```

A null result means no validated route is available. Hold or reject delivery according to the application's contract. Keep the returned version for the entire message. Run `IRouteController.RunAsync(stop)` once per container for continued monitoring, or refresh explicitly. Await and cancel the loop as part of host shutdown.

Each participant stages a version before the probe runs. `ForwardingTable` implements the receiving side of staging and next-hop lookup. For remote nodes, transport the control messages and acknowledgements over your authenticated link. Send live data only using the version selected by `INetworkManager`. The application owns its message transport, sequencing and deduplication.

Use `RoutingPolicies.Application`, `RealTime` or `Batch` per stream, or register a named `IRoutePolicy`. Peers require volunteering, permission on the stream and spare capacity in both directions. The default peer policy also requires an independent tested fallback. Inspect missed RTT targets through `IRouteController.Inspect`.

## Measured relays and shared updates

Use `IRelayBandwidthMonitor.RegisterMeasured` for a volunteer whose available bandwidth changes. The two advertised rates cap the work the player accepts. Forwarding starts at zero. A transport feeds one `RelayTrafficSampler` with newly acknowledged upload bytes and received download bytes across the link. Count each byte once. Supply current queue delay, backlog and loss from the transport.

```csharp
static Task MeasureAsync(IServiceProvider services, IRouteParticipant peer,
    RelayTrafficSampler counters, Func<(RelayLoad Upload, RelayLoad Download)> readLoad,
    CancellationToken stop)
{
    var monitor = services.GetRequiredService<IRelayBandwidthMonitor>();
    var session = monitor.RegisterMeasured(new("peer")
    {
        Relay = RelayRole.Peer,
        SpareUploadKbps = 2000,
        SpareDownloadKbps = 1000
    }, peer, new() { LocalUploadKbps = 150, LocalDownloadKbps = 300 });
    return counters.RunAsync(monitor, session, TimeSpan.FromMilliseconds(250), stop, readLoad);
}
```

Supervise this task separately from route refreshes. By default, the manager keeps a 20% margin, deducts the player's own allowance and requires three corroborating windows to grant more capacity. Congestion can retire a relay on the next report. Quiet traffic reveals little about spare capacity. Use representative traffic or a bounded, approved load test to qualify an idle relay.

For one identical update to multiple authorised subscribers, track each flow with `SharedPublication = true` and the same rate. Set `RequireRelay = true` to prevent direct fan-out and `AllowPeers = true` to permit volunteers. After validation, resolve `IPublicationPlanner` and call `PlanSingleUpload(source, stream, subscribers)`. Send one payload with the returned branch's targets. If no common tested hub fits, the plan defers the entire audience. If multiple uploads are affordable, `INetworkManager.PlanPublication` can split by next hop.

At each receiver call `ForwardingTable.PlanForwarding(previousHop, targets)`. Save locally only when `DeliverLocally` is set. Forward once per returned branch and handle `Unavailable` explicitly. The host supplies transport, subscriber authorisation and the mapping between local Memory repository events and network messages.

## Placement

Resolve `InterfaceDB.Networking.Routing.Groups.IGroupCoordinator` in a separate DI scope for each match. Supply complete membership, in-world movement and fresh measurements to approved hosts at a simulation tick. The local host moves opaque member snapshots on a split, merge or migration. Implement `IGroupHandover` to provision remote sessions and transfer authority in your deployment.

The [networking guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/network-managers.md) and [runnable example](https://github.com/ToolMaker/InterfaceDB/tree/main/samples/InterfaceDB.Networking.Demo) cover host selection, TCP integration and synthetic latency comparisons. The package cannot guarantee a latency target or decide gameplay outcomes.

## Versions and support

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/README.md)

InterfaceDB runs on managed .NET 10.

[Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
