<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Network managers

Choose direct routing in core or one optional networking manager per service provider. The P2P manager supports volunteer relays. The dynamic server manager only assigns forwarding to workers started through approved agents.

## Package choice

| Application needs | Packages | Registration |
| --- | --- | --- |
| Existing storage and direct TCP | Existing packages | No change |
| A replaceable direct manager | `InterfaceDB` | `services.AddInterfaceDbNetworking()` |
| Adaptive peer-to-peer routing | `InterfaceDB.Networking.P2P` | `services.AddInterfaceDbP2PNetworking()` |
| Managed servers only | `InterfaceDB.Networking.DynamicServers` | `services.AddInterfaceDbDynamicServers()` |
| Routing for new store connections | Add the matching `InterfaceDB.Transport` | Set `TcpStoreClientOptions.Routing` for that connection |

Both .NET 10 managers depend on the matching `InterfaceDB.Networking` shared library, which depends on the `InterfaceDB` core package. Neither manager pulls in the other. No particular transport, game engine, hosting provider or identity provider is required.

For peer routing, reference `InterfaceDB.Networking.P2P` and register `AddInterfaceDbP2PNetworking()`. Server-only workloads use the dedicated registration and host adapters below.

Install the package for your chosen manager at `1.0.0-preview.24`. NuGet restores its shared dependencies. Match the version of your other InterfaceDB packages.

For a local development build, use a separate feed with a distinct prerelease label from the repository root.

```powershell
./Scripts/Pack-NetworkingPreview.ps1 -Revision 3
# Include the matching transport packages when using TCP
./Scripts/Pack-NetworkingPreview.ps1 -Revision 3 -IncludeTransport
```

This writes to `artifacts/networking-preview`. Add the directory as a local NuGet source and select the same preview version for all InterfaceDB references in the consuming project. Give a subsequent local rebuild a new `-Revision` to avoid reusing cached packages. The script never publishes packages.

Run the [P2P demo](../samples/InterfaceDB.Networking.Demo) directly from source with `dotnet run -c Release --project samples/InterfaceDB.Networking.Demo`. The [P2P package README](../src/InterfaceDB.Networking.P2P/README.md) has a minimal registration and route-selection example.

## Dynamic servers

Install `InterfaceDB.Networking.DynamicServers` when clients must remain endpoints. Use `Idb.Networking.DynamicServers` and create one async DI scope per match. The [server setup](../src/InterfaceDB.Networking.DynamicServers/README.md) shows the registrations. The [worker example](../samples/InterfaceDB.Networking.DynamicServers.Demo) starts separate local processes and transfers state over private pipes. To run it from the source checkout use `dotnet run -c Release --project samples/InterfaceDB.Networking.DynamicServers.Demo`.

### What runs where

| Component | Responsibility | Lifetime |
| --- | --- | --- |
| Player | Keep a local Memory repository, provide its approved control endpoint, publish and receive game events | Player connection |
| Shell agent | Measure the site, answer the manager, activate and release a worker by lease | Available while the location is eligible |
| Server worker | Stage routes, forward only authorised messages and optionally hold simulation state | One activation, possibly serving several groups |
| Main manager | Compare sites, account for all groups, approve transfers and retire unused workers | One match or coordinated capacity pool |

A shell is a small agent at an approved location. A cloud control service with equivalent telemetry and lifecycle operations can implement the same interface. Starting a worker locally does not change its physical region. To change regions the manager needs another reachable site with current measurements. A new site enters through the host's `IServerShell` configuration. The player protocol has no operation to create one.

### Monitor and choose

1. Register a shell for each approved site. Use `ServerShell` with an `IServerTelemetry` source and an `IServerInstanceFactory`, or implement `IServerShell` over an authenticated remote control link. Keep server and client IDs separate. Never register a client-supplied participant as an agent.
2. Supply a complete `ServerFrame` with a new simulation tick, `ServerPlayer` entries and authorised `ServerStream` subscriptions. Each player carries position, optional velocity and a stable control participant. The manager groups by predicted interaction range. An explicit subscription between two ranges joins those ranges so both endpoints use a common host. Remove subscriptions when they cease to be relevant. Subscribing everybody to everybody will join the entire match.
3. Run `IDynamicServerManager.RunAsync(source, stop)` or call `ReconcileAsync` at your own tick boundary. The loop checks all configured sites, including dormant ones. A new site starts with zero forwarding budget. The default poll interval is 250 ms. The site reports one measured traffic window and current player-to-site link observations. The same fresh window may be reused across multiple game ticks. It counts once towards recovery and retains its original expiry.
4. For continuously sampled sites, run `SampledServerTelemetry.RunAsync` in the agent. Feed its sampler newly acknowledged upload bytes and unique received download bytes. Supply local backlog, extra queue delay and loss from the transport. The agent retains the worst queue and loss between polls. Keep sampling independent of worker startup. When idle, use a bounded transfer to an approved measurement partner if needed. Silent links alone cannot establish spare bandwidth.
5. Each group needs sufficient capacity on every player link and sufficient aggregate upload and download at the site. The manager counts separate payloads separately and charges one ingress for identical shared publications at a common rate. It applies the configured minimum per player and subtracts the reservations for earlier groups. Shortlisted sites are ranked by the selected RTT objective, then stability and available capacity. The planner can revisit earlier allocations if another group would be stranded. The search is bounded and can return `Unmeasured` if no plan is found within that limit.

For example, 99 subscribers to the same 100 kbps update use 100 kbps of incoming payload at their server and 9,900 kbps of outgoing payload. A server with 6,000 kbps of available upload cannot serve that whole audience, even if its ping is excellent. Allow extra capacity for actual wire overhead.

### Test, transfer and retire

- The manager activates the selected workers in parallel. A request is tied to a unique lease. Returning an endpoint as a server, returning the wrong lease or failing to start a worker disqualifies that activation. The manager can try another measured placement in the same tick.
- Every route contains exactly one managed server. Sender, worker and recipient confirm the staged path. An `IRouteProbe` tests actual delivery before cutover. Optional `MaximumRouteRtt` provides a hard admission limit. The default compares measured candidate RTTs without this extra cutoff. A stable path can reuse its confirmation for up to five seconds, subject to fresh site and link evidence. It is tested again when the session, participant or lease changes.
- `IGroupHandover` receives the complete expected and proposed plans, including each `GroupSession.ServerLeaseId`. Keep the old authority active while staging. Confirm state and recheck the deadline before committing. A rejection keeps the prior owner. The built-in implementation stores state in the manager process. The example implements cross-process transfer. A real deployment needs durable recovery if its only holder of state fails.
- During a planned move, a healthy prior route remains usable until the commit. Known overload, lost evidence and departed endpoints can withdraw routes immediately. A failed placement never sends traffic directly to another player. Check `INetworkManager.GetRoute` or `IPublicationPlanner.PlanSingleUpload` before delivery. A null route or unavailable audience is a signal to defer, reduce demand or reject the operation.
- After a successful handover, old workers drain in-flight messages for two seconds by default. Reuse during that interval keeps the same lease. Afterwards the shell releases the worker. An agent reporting a lost worker identifies its exact `LostLeaseId`. A replacement gets a new lease and group identity. A failed release is retried on later checks. Cancel and await the loop, then dispose the match scope to release remaining workers.
- Use `Inspect()` to see each site's phase, measured limits and reservations. `Suspended` indicates retained ownership without usable forwarding. `Current` identifies the last committed plan. Server monitoring never grants database access. The application remains responsible for authenticating sites and endpoints, applying incoming events and handling ordering, deduplication, retries and storage recovery.

The process demo follows two regional pairs as their interaction ranges meet. It then limits the middle site's upload, leaves the South African pair in play, introduces a queue at their preferred site and verifies recovery. Regional RTTs and capacity inputs are scripted. Worker processes, control messages, forwarding checks, state copies and local Memory repository operations are real.

## P2P setup

The following sections describe `InterfaceDB.Networking.P2P`. Its routing controller can use direct connections, approved infrastructure and consenting peer hubs. The two profiles share the traffic sampler, route staging and forwarding table.

1. Register the sender, destination and approved relays with `INetworkTopology.Register`. Use stable logical IDs. The participant represents the node's authenticated control connection. A local `ForwardingTable` is sufficient for an in-process node.
2. Track a `NetworkFlow(source, destination, stream)` with a `RouteRequest`. Use a separate flow for each subscriber and traffic class. Upload reservations include every forwarded copy. An empty `AllowedRelays` restricts the stream to direct delivery.
3. Register a singleton `IRouteProbe` for the application transport. Alternatively, implement `IProbeChannel` for three correlated echoes. The channel must send over the proposed route, return the matching nonce from the far end and provide the sustainable rate and cost. An echo alone cannot establish spare bandwidth. The control link, probe channel and any custom policies must support concurrent calls.
4. Await `IRouteController.RefreshAllAsync` for one pass, or start and supervise a single `RunAsync(stop)` task for the application lifetime. It refreshes immediately. Cancel and await the task at shutdown. Registering a manager starts no background worker.
5. Resolve `INetworkManager.GetRoute(flow)` at the boundary of each message or new connection. Keep that immutable result throughout delivery. A null route calls for an application decision to wait, shed work or reject the operation. Never bypass admission by silently sending direct.
6. Report a known delivery failure with `IRouteController.ReportFailure(flow, version)`. It affects only the matching active version. For a manually managed node, re-register its spare upload and download rates as load changes. Use the bandwidth monitor below for measured nodes. Call `RemoveNode` on departure and `Untrack` when a subscription ends.

A host that already has path telemetry can register an `ILinkObservationSource`. It supplies an in-memory snapshot of directed links for each request. A shortest-path search over unexpired, eligible links proposes one additional path through up to 16 relays. Geography orders the single-relay candidates. The controller rotates the remaining probe slots so remote alternatives receive tests. The sum of link RTTs is a search estimate. It guarantees neither the end-to-end time nor a bound on it.

### Activation and failure

- The sender, all relays and the destination must acknowledge the same version and attempt ticket. A missing, mismatched or late acknowledgement cannot activate a path.
- The probe measures that exact staged path separately from application traffic. It must honour cancellation. A timeout, insufficient capacity or unsuccessful probe disqualifies the path for the pass.
- Default planned switches require two consecutive improvements of at least 10%. A failed active path can use a tested replacement immediately. Commit checks membership, current node registrations, expiry, available capacity and approval again.
- The sender selects an active route through `GetRoute`. A staged forwarding entry by itself only describes the path. Include the flow and version on each frame. Each node checks the authenticated previous hop using `ForwardingTable.TryForward`. At the sender supply a null previous hop. At the destination a successful lookup returns a null next hop.
- Old forwarding entries remain available for in-flight messages through their retention deadline. This never grants a retired sender new permissions. The application owns ordering, replay protection, deduplication and delivery acknowledgements. A route change never retries a write.
- Use one control authority for a flow. Scope remote tables to its lifetime or reset them on authority replacement. The sample table is in memory. Synchronize clocks or translate retention deadlines on remote participants. The echo sampler times round trips with the sender's monotonic clock.

Default settings allow six paths per flow per refresh and eight concurrent flows. Probes have a one-second deadline, routes have a 20-second validation lifetime and the drain allowance is ten seconds. Size forwarding tables for active flows, candidates and retained versions. Configure the sweep interval and concurrency for the measured duration of a complete pass. Routes expire even when a sweep falls behind. Use a custom sampler when three echoes cannot finish within the configured timeout.

### Workloads, peers and admission

| Policy | Default priority | Lower scores favour |
| --- | ---: | --- |
| `RoutingPolicies.RealTime` | 100 | RTT with penalties for jitter and loss |
| `RoutingPolicies.Application` | 50 | RTT, jitter, loss and operator cost |
| `RoutingPolicies.Batch` | 0 | Low cost, spare bandwidth and low loss |

A request can override its priority. With at least two concurrent flows, the monitoring loop reserves independent capacity for priority zero and below, so a blocked batch sweep does not postpone the interactive sweep. Higher priority reservations can displace lower priority reservations. This accounts for declared relay throughput. It does not shape traffic from other applications or schedule packets inside a router. Register additional uniquely named `IRoutePolicy` implementations for other workloads.

A volunteer must advertise `RelayRole.Peer`. Each affected stream must opt in with `AllowPeers`. The default also requires an independently tested fallback without volunteer relays. A fallback is rechecked on use because it holds no reservation. Never give a relay simulation authority or storage permissions solely for forwarding.

Set `RequireRegion` if the stream needs fresh coarse regions on its endpoints and relays. The host can populate `NetworkNode.Region` and `RegionObservedAt` after validating a session or asking the connecting device for permission. For example, an application using Keycloak can map its approved region claim at login and refresh the observation at reconnect. A profile region is a hint. It may differ from the current device location. Keep raw coordinates and tokens out of the routing table. Replace `INodeAdmissionPolicy` for stricter requirements. A route requiring additional information reports `AdmissionRequired` and the affected endpoint IDs via `Inspect`. Unrelated storage and flows retain their own policies.

`TargetRtt` is an observable budget. A useful path can still be over budget. Inspect `MeetsTarget`, then let the application decide whether to regroup, adjust the interaction or defer optional traffic.

## A player can host a relay while the connection is healthy

Use `IRelayBandwidthMonitor.RegisterMeasured` in place of `Register` for a variable-capacity relay. The node sets a hard ceiling in each direction. Keep the returned `RelaySession` for this connection only. Reconnecting issues a new session. A sample from the previous player connection cannot grant capacity to the replacement.

1. Maintain a `RelayTrafficSampler` across the streams that share the bottleneck. Call `AcknowledgeUpload` for newly confirmed bytes and `ReceiveDownload` for unique received bytes. Include local traffic serviced by this link. Exclude repeated acknowledgements, retransmissions and queued socket writes.
2. Run the sampler's `RunAsync` task alongside the controller, or call `Capture` and `Report` manually. Use one writer for the measurement windows. For a remote participant, send reports through its authenticated control link and translate `EndedAt` into the controller's time domain, preserving their age. Measure duration with a monotonic clock.
3. Supply independent `RelayLoad` values for upload and download. Use `Backlogged` when the transport had work waiting for that direction. Supply excess queue delay above normal propagation time and loss as a fraction. The sampler observes only what the host feeds it. It never inspects other household traffic.
4. Inspect `monitor.Inspect(session)` for delivered rates, forwarding limits, reservations, expiry and congestion. The unused allowance is the forwarding limit minus reservations. Continue probing whole routes even when a hub has ample bandwidth.

A 250 ms interval is a starting point. The minimum window defaults to 100 ms. Sample before the two-second evidence lifetime expires. Shorter windows react faster and are more sensitive to bursty acknowledgements. The response time includes measurement, telemetry delivery and the wait for the next message.

| Evidence | Default decision |
| --- | --- |
| New or recovering relay | Start each unavailable direction at zero. Grant increases after three qualifying windows, using their lowest safe rate. |
| Backlog and reduced delivered rate | Lower the forwarding allowance on that report. Release excess work in priority order and check tested backups. |
| At least 25 ms of extra queue delay or 5% loss | Withdraw forwarding on the affected direction even when throughput is high. The player remains an endpoint. |
| Low application demand | Retain work that is still demonstrably delivered. Unused capacity expires without fresh evidence. |
| Lost reports or departure | Reject expired capacity on lookup or refresh. Call `RemoveNode` immediately on disconnect. |

For example, 31,250 newly acknowledged bytes in 250 ms yield 1,000 kbps. The default 20% margin leaves 800 kbps. A `LocalUploadKbps` allowance of 150 leaves at most 650 kbps for relay uploads, further limited by the volunteered ceiling. Download is accounted for separately. Allow for headers, peaks and gameplay traffic when sizing reservations.

Delivered throughput is evidence of what passed through the link. It cannot reveal how much more an idle line could carry. A quiet player may never qualify. If a deployment needs an explicit capacity check, use a bounded, paced transfer to an approved participant and count confirmed delivery. Stop the test on pressure. A line-speed label or a small ping cannot supply this measurement.

## One update to many local Memory stores

Track one flow per authorised subscriber. Use `SharedPublication = true` only when the publisher sends a single common payload for the same source, stream and rate to each first hub. A 100 kbps shared update sent through one hub to four players consumes 100 kbps incoming and 400 kbps outgoing there. Separate per-recipient payloads, including different ciphertexts, need their own reservations. Intermediate relays are charged conservatively per flow.

- For a constrained publisher, also set `RequireRelay = true`. Resolve `IPublicationPlanner` and call `PlanSingleUpload` at each update. It uses a common active hub or promotes compatible tested backups together after checking the combined capacity. If that is impossible, the plan lists the whole audience in `Unavailable` and sends nothing. A game might coalesce position updates while preserving ordered actions for later delivery.
- When a publisher can support multiple uploads, call `INetworkManager.PlanPublication`. This produces one branch per distinct next hop. A partial failure can create two branches. If `RequireRelay` is false, direct routes can also produce one upload per destination.
- Send the payload once per branch with only its `Targets`. Each target identifies a subscription and a staged version. The receiver uses `ForwardingTable.PlanForwarding` with the authenticated previous hop, delivers locally if requested and repeats the split for the remaining branches. Handle rejected entries explicitly. Bound the target list, validate subscription permissions and protect the message in the host protocol.

Keep one Memory repository per player. Publish locally authored notifications, apply incoming messages explicitly and avoid echoing remote saves as new local events. A relay needs forwarding permission only. It does not inherit access to player stores. Each application defines message identity, ordering, retries, conflict handling and any catch-up after disconnect.

## TCP connections

```csharp
var flow = new NetworkFlow("client-a", "store-eu", "records");
var binding = new TcpRouteBinding(flow, new Dictionary<string, DnsEndPoint>
{
    ["edge"] = new DnsEndPoint("edge.example.test", 7443)
});
var routed = connection with { Routing = binding };
services.AddTcpRepository(repositoryOptions with { Connection = routed });
```

`TcpRouteBinding` is in `Idb.Transport`. `AddTcpRepository` supplies the manager through DI. For a low-level client or peer connection, set `binding with { Manager = manager }` explicitly. The approved endpoint map is copied at construction. A relay must forward an opaque byte stream to the same store. The client keeps the original TLS name, configured authentication and compatibility checks. Missing routes, wrong streams and unknown or multi-relay paths are rejected before the socket is opened. Limit these flows to compatible candidates and use `binding.Supports(route)` in the probe.

[The TCP probe example](../samples/InterfaceDB.Networking.Demo/TcpStoreProbe.cs) times three authenticated Ping commands after connection setup. Give concurrent probe paths dedicated health aliases with independent Ping-only backends. A normal data session holds an exclusive lease. The example avoids competing for that lease. Current sockets stay on their original path until the application closes them. Reconnect at a safe boundary. Resolve any uncertain commit outcome before deciding what to send next.

## P2P interaction groups

Create one DI scope per match. Supply a complete `GroupFrame` to `IGroupCoordinator.ReconcileAsync` before applying writes at its tick. Include each member's in-world position and velocity, plus fresh `LinkObservation` readings from members to approved hosts. A controller's active validation can be converted with `LinkObservation.FromRoute`. Only include hosts authorised to own that simulation. No group's placement depends on a batch subscriber unless the application includes it in that group.

The default `IInteractionGrouper` computes closest approach during the prediction window and groups connected members, including chains of interactions. The default `IHostSelectionPolicy` ranks common hosts by worst player RTT, then average and spread. Set `GroupingOptions.Objective` to `PlacementObjective.LowestMeanRtt` to prioritise the equal-weight average. Both policies hold a healthy incumbent through small changes. Replace either collaborator independently.

Only fresh, capacity-qualified observations for every member make a host eligible. An incomplete frame of measurements yields `Unmeasured` and leaves the old plan in place. Reconcile again with fresh observations. A missing member in a successful full frame has left. A merge, split or migration issues new session IDs. Unchanged sessions retain their IDs.

The default `IGroupHandover` runs locally. `ILocalGroupState` carries one opaque snapshot per member per tick, rejects writes from retired sessions and transfers retained members' snapshots atomically. Store individual events separately if every event matters. The snapshot API does not provide a durable event log.

For distributed operation, register your `IGroupHandover` before adaptive networking. It must prepare hosts, transfer state, confirm readiness and compare the expected plan before switching at the requested tick. Recheck expiry before committing. Reject a failed handover without retiring the previous owners. The package does not provision cloud resources or arbitrate combat.

## Interpreting the P2P demo

The demo compares a fixed host, lowest-worst-RTT placement and lowest-mean-RTT placement on identical synthetic input. Four regions start apart, all 100 players converge, then two nearby South African players remain. Each player sends one accepted event to the next member in the same interaction group. The display estimate uses half the shooter's RTT plus half the recipient's RTT, eight milliseconds for a decision and sixteen for display. A notice is late if it arrives after a scripted cover transition at 80 ms.

The second scenario tests four forwarding subscriptions, a distant batch stream, reduced download and upload capacity, recovery and a peer departure. The demo checks staged next hops and state transfer in process.

The third scenario uses five real Memory repositories with simulated links and counters. The author saves seven events. Four subscribers verify every saved event through their own repositories. A queue increase moves forwarding from a player to infrastructure. After recovery and fresh route tests the player resumes forwarding, then leaves. The check expects seven simulated sender uploads and 28 verified saves. The application explicitly delivers each message. Registering the package alone leaves storage local.

For a bounded local measurement, run `dotnet run -c Release --project samples/InterfaceDB.Networking.Demo -- --measure-loopback`. It transfers 288 KiB of payload per direction over a local TCP connection. Each upload is counted after the partner checks the payload and acknowledges the sequence. Window five deliberately holds one outgoing message for 60 ms. The example skips that route sweep so the report itself must trigger fallback. The rates and hold times are measured. The candidate route RTTs remain scripted. This is a functional check on one machine and cannot estimate an internet connection's maximum or available bandwidth.

For a real deployment, measure actual input-to-display delay, queueing, handover stalls, missed or duplicate events and player perception. Lowering the worst RTT can still increase late notices for some players.
