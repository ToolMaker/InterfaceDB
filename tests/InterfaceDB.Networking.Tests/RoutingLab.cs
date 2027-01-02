// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Networking.P2P;
using InterfaceDB.Networking.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Routing;

internal sealed class ManualTime : TimeProvider
{
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());
    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

internal sealed class RoutingLab : IDisposable, IRouteProbe
{
    public readonly ManualTime Clock = new();
    public readonly ServiceProvider Services;
    public readonly INetworkManager Manager;
    public readonly INetworkTopology Topology;
    public readonly IRouteController Controller;
    public readonly NetworkFlow Flow = new("a", "b", "match");
    public readonly ConcurrentQueue<NetworkRoute> Probes = new();
    public readonly Dictionary<string, ForwardingTable> Tables = [];
    public Func<NetworkRoute, CancellationToken, ValueTask<PathMeasurement?>>? Measure { get; set; }
    public Func<NetworkRoute, PathMeasurement?> Sample = route => Reading(route.IsDirect ? 100 : 10);

    public RoutingLab(RoutingOptions? options = null, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection().AddSingleton<TimeProvider>(Clock)
            .AddSingleton<IRouteProbe>(this).AddInterfaceDbNetworking();
        configure?.Invoke(services);
        services.AddInterfaceDbP2PNetworking(options).AddInterfaceDbNetworking();
        Services = services.BuildServiceProvider(new ServiceProviderOptions() { ValidateOnBuild = true, ValidateScopes = true });
        Manager = Services.GetRequiredService<INetworkManager>();
        Controller = Services.GetRequiredService<IRouteController>();
        Topology = Services.GetRequiredService<INetworkTopology>();
        Add("a");
        Add("b");
        Topology.Track(new(Flow));
    }

    public void Add(string id, RelayRole role = RelayRole.None, long available = 1000, string? region = null)
    {
        if (!Tables.TryGetValue(id, out var table)) Tables[id] = table = new(id, clock: Clock);
        Topology.Register(new(id)
        {
            Relay = role,
            Region = region,
            RegionObservedAt = Clock.GetUtcNow(),
            SpareUploadKbps = available,
            SpareDownloadKbps = available
        }, table);
    }

    public ValueTask<PathMeasurement?> MeasureAsync(NetworkRoute route, long requiredKbps, CancellationToken ct)
    {
        Probes.Enqueue(route);
        return Measure is not null ? Measure(route, ct) : ValueTask.FromResult(Sample(route));
    }

    public static PathMeasurement Reading(double milliseconds, long rate = 1000, double cost = 0,
        double jitter = 0, double loss = 0) =>
        new(TimeSpan.FromMilliseconds(milliseconds), TimeSpan.FromMilliseconds(jitter), loss, rate, cost);

    public Task Refresh() => Controller.RefreshAllAsync();
    public NetworkRoute Active => Manager.GetRoute(Flow) ?? throw new AssertFailedException("No live route.");
    public RoutingStatus Status => Controller.Inspect(Flow);
    public void Dispose() => Services.Dispose();
}
