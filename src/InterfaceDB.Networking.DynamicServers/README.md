# InterfaceDB.Networking.DynamicServers

Route InterfaceDB sessions through managed servers. Use bandwidth and demand to select capacity and move active sessions between servers.

```powershell
dotnet add package InterfaceDB.Networking.DynamicServers --version 1.0.0-preview.23
```

Each client can keep its own Memory repository. Only workers created by approved `IServerShell` providers can forward messages. Every active route includes exactly one of those workers. Clients have no relay registration, election or direct fallback in this profile.

## Run a match

Configure one shell per approved site. A shell is a lightweight telemetry and lifecycle agent. Its forwarding worker can be stopped while the agent continues to measure the site's links. The example below uses existing shell adapters supplied by the host.

```csharp
using Idb.Networking;
using Idb.Networking.DynamicServers;
using Idb.Networking.Groups;
using Microsoft.Extensions.DependencyInjection;

static async Task RunMatchAsync(IEnumerable<IServerShell> sites, IRouteProbe probe,
    IServerFrameSource frames, CancellationToken stop)
{
    var services = new ServiceCollection();
    foreach (var site in sites) services.AddSingleton<IServerShell>(site);
    services.AddSingleton<IRouteProbe>(probe);
    services.AddInterfaceDbDynamicServers(new()
    {
        PollInterval = TimeSpan.FromMilliseconds(250),
        DrainTime = TimeSpan.FromSeconds(2)
    }, new() { InteractionRadius = 15, RequiredKbpsPerMember = 100 });

    await using var host = services.BuildServiceProvider();
    await using var match = host.CreateAsyncScope();
    var manager = match.ServiceProvider.GetRequiredService<IDynamicServerManager>();
    await manager.RunAsync(frames, stop);
}
```

Supply new complete `ServerFrame` snapshots with increasing ticks. A frame includes each player's position, control participant and authorised subscriptions. A host that already has a game loop can await `ReconcileAsync(frame, stop)` at a tick boundary. Choose one driver per match. Resolve `INetworkManager` and `IPublicationPlanner` from the same scope as the manager.

Cancel and await the loop before disposing the match. The site instances passed to `AddSingleton(instance)` belong to the caller. Use one authority per capacity pool or have a provider partition capacity for multiple matches.

## Supply an agent

```csharp
static ServerShell CreateAgent(IServerTelemetry telemetry, IServerInstanceFactory workers)
{
    var site = new ServerSite("south", UploadCeilingKbps: 20_000, DownloadCeilingKbps: 10_000)
    {
        Bandwidth = new()
        {
            HeadroomFraction = 0.20,
            LocalUploadKbps = 500,
            LocalDownloadKbps = 300,
            RecoveryWindows = 3
        }
    };
    return new ServerShell(site, telemetry, workers);
}
```

- Supply one `RelayTrafficWindow` per reporting period and a fresh `LinkObservation` for each measured player-to-site link. An omitted link is ineligible. Use the manager clock for report timestamps and link expiry.
- For continuous sampling at the site, feed a `RelayTrafficSampler` with confirmed bytes from the transport and supply measured links with `IServerLinkSource`. Run `SampledServerTelemetry.RunAsync` on the agent with its local queue and loss readings. Run it independently of the lifetime of the worker. A quiet site needs representative, bounded measurement traffic to establish capacity.
- `LocalServerFactory` starts and stops an in-memory forwarding table. An `IServerInstanceFactory` can instead start processes or hosted services. A remote shell adapter must authenticate the control link, fence delayed requests by lease ID and arrange lease expiry if the manager fails.
- The default handover stores opaque player state in the manager process. Register an `IGroupHandover` for remote ownership and snapshot transfer. Each proposed session identifies its exact server lease. Confirm all state before committing. After a rejection the old plan remains authoritative.
- Inspect `manager.Inspect()` for measured limits, reservations, players and worker phase. Use `INetworkManager.GetRoute` to check live eligibility. A suspended session can retain state while forwarding is unavailable. Defer or coalesce work when the result is null.

The [example](https://github.com/ToolMaker/InterfaceDB/tree/main/samples/InterfaceDB.Networking.DynamicServers.Demo) starts actual local worker processes with simulated regional conditions. The [guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/network-managers.md) describes the lifecycle and placement rules. The package includes no cloud-specific provisioning or automatic database replication.

## Versions and support

Use matching InterfaceDB package versions. [Preview.23 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.23/documentation/preview23-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/README.md)

InterfaceDB runs on managed .NET 10. The project plans future Rust engine work. Long-term C# support remains undecided, with no retirement date set.

[MIT license](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE) · [Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
