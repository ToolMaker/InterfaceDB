// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Collections.Immutable;
using InterfaceDB.Networking.DynamicServers;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;
using InterfaceDB.Networking.Routing.Groups;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.DynamicServers;

internal sealed class ManualClock : TimeProvider
{
    private long _ticks;
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public void Advance(int ms = 250) => Interlocked.Add(ref _ticks, TimeSpan.FromMilliseconds(ms).Ticks);
}

internal sealed class TestSite : IServerShell, IAsyncDisposable
{
    private readonly ServerShell _shell;
    public readonly ManualClock Clock;
    public readonly LocalServerFactory Instances;
    public ServerSite Site { get; }
    public int Rtt;
    public int Upload = 1000, Download = 1000;
    public RelayLoad LoadUp, LoadDown;
    public int Starts, Stops, Samples;
    public bool StartFails, WrongLease, Missing;
    public int ReleaseFailures;
    public int IntervalMs = 250;
    public readonly Dictionary<string, PathMeasurement?> Paths = [];
    public Func<ServerSample, ServerSample>? Transform;
    public IRouteParticipant? MisconfiguredParticipant;
    public Func<CancellationToken, Task>? OnSample;

    public TestSite(ManualClock clock, string id, int rtt, int recovery)
    {
        Clock = clock;
        Rtt = rtt;
        Site = new(id, 50_000, 50_000)
        {
            Bandwidth = new()
            {
                RecoveryWindows = recovery,
                HeadroomFraction = 0,
                MinimumWindow = TimeSpan.FromMilliseconds(5)
            }
        };
        Instances = new(clock);
        _shell = new(Site, this, Instances);
    }

    public async ValueTask<ServerSample?> ObserveAsync(ImmutableArray<string> players, CancellationToken ct)
    {
        Samples++;
        if (OnSample is not null) await OnSample(ct);
        if (Missing) return null;
        var now = Clock.GetUtcNow();
        var links = ImmutableArray.CreateBuilder<LinkObservation>();
        foreach (var player in players)
        {
            var path = Paths.TryGetValue(player, out var custom) ? custom : ServerLab.Path(Rtt);
            if (path is not null) links.Add(new(player, Site.Id, path, now.AddSeconds(4)));
        }
        var sample = new ServerSample(new(now, TimeSpan.FromMilliseconds(IntervalMs),
            new(Upload * IntervalMs / 8, LoadUp), new(Download * IntervalMs / 8, LoadDown)), links.ToImmutable());
        return Transform?.Invoke(sample) ?? sample;
    }

    public async ValueTask<ServerActivation?> ActivateAsync(Guid leaseId, CancellationToken ct)
    {
        Starts++;
        if (StartFails) throw new IOException("Simulated startup failure");
        var instance = await _shell.ActivateAsync(leaseId, ct);
        if (MisconfiguredParticipant is not null) return instance! with { Participant = MisconfiguredParticipant };
        return WrongLease ? instance! with { LeaseId = Guid.NewGuid() } : instance;
    }

    public async ValueTask ReleaseAsync(Guid leaseId, CancellationToken ct)
    {
        Stops++;
        if (ReleaseFailures > 0)
        {
            ReleaseFailures--;
            throw new IOException("Simulated shutdown failure");
        }
        await _shell.ReleaseAsync(leaseId, ct);
    }

    public ValueTask DisposeAsync() => _shell.DisposeAsync();
}

internal sealed class ServerLab : IAsyncDisposable, IRouteProbe
{
    public readonly ManualClock Clock = new();
    public readonly Dictionary<string, ForwardingTable> Clients = [];
    public readonly ConcurrentQueue<NetworkRoute> Probes = new();
    public readonly ServiceProvider Root;
    private readonly AsyncServiceScope _scope;
    public readonly IDynamicServerManager Manager;
    public readonly INetworkManager Routes;
    public readonly IPublicationPlanner Publications;
    public readonly TestSite West, East;
    public IServiceProvider Services => _scope.ServiceProvider;
    public static readonly NetworkFlow Flow = new("a", "b", "movement");
    public Func<NetworkRoute, CancellationToken, ValueTask<PathMeasurement?>>? OnProbe;

    public ServerLab(int recovery = 1, DynamicServerOptions? options = null, GroupingOptions? grouping = null,
        Action<IServiceCollection>? configure = null)
    {
        West = new(Clock, "west", 10, recovery);
        East = new(Clock, "east", 60, recovery);
        var services = new ServiceCollection().AddInterfaceDbNetworking().AddSingleton<TimeProvider>(Clock)
            .AddSingleton<IServerShell>(West).AddSingleton<IServerShell>(East).AddSingleton<IRouteProbe>(this);
        configure?.Invoke(services);
        services.AddInterfaceDbDynamicServers(options, grouping ?? new() { InteractionRadius = 10 })
            .AddInterfaceDbNetworking();
        Root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        _scope = Root.CreateAsyncScope();
        Manager = Services.GetRequiredService<IDynamicServerManager>();
        Routes = Services.GetRequiredService<INetworkManager>();
        Publications = Services.GetRequiredService<IPublicationPlanner>();
    }

    public ServerPlayer Player(string id, double x = 0, double vx = 0)
    {
        if (!Clients.TryGetValue(id, out var table)) Clients[id] = table = new(id, clock: Clock);
        return new(new(id, x, 0, vx), table);
    }

    public ServerStatus Status(string id) => Manager.Inspect().Single(s => s.SiteId == id);
    public ServerFrame Frame(long tick) => new(tick, [Player("a"), Player("b")], [new(Flow, 100, true)]);

    public async Task<GroupUpdate> Step(ServerFrame frame, int advance = 250, CancellationToken ct = default)
    {
        Clock.Advance(advance);
        return await Manager.ReconcileAsync(frame, ct);
    }

    public async Task Apply(ServerFrame frame)
    {
        Assert.AreEqual(GroupUpdate.Applied, await Step(frame));
        Assert.AreEqual(frame.Tick, Manager.Current.Tick);
    }

    public static PathMeasurement Path(double ms, long kbps = 50_000) =>
        new(TimeSpan.FromMilliseconds(ms), TimeSpan.Zero, 0, kbps);

    public ValueTask<PathMeasurement?> MeasureAsync(NetworkRoute route, long requiredKbps, CancellationToken ct)
    {
        Probes.Enqueue(route);
        if (OnProbe is not null) return OnProbe(route, ct);
        return ValueTask.FromResult<PathMeasurement?>(Path(route.NextHop == West.Site.Id ? West.Rtt : East.Rtt));
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await Root.DisposeAsync();
        await West.DisposeAsync();
        await East.DisposeAsync();
    }
}
