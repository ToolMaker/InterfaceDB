// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Globalization;
using InterfaceDB.Networking.DynamicServers;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Groups;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Samples.Networking.DynamicServers;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args is ["--worker", var site, var lease])
        {
            await WorkerProtocol.ServeAsync(site, Guid.ParseExact(lease, "N"));
            return;
        }

        Console.WriteLine("Dynamic servers | four local Memory stores, separate worker processes, simulated regional links");
        Console.WriteLine("Tick   Assignment            Live processes   Change");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = stop.Token;
        var clock = new TraceClock();
        var factory = new WorkerFactory(clock);
        var handover = new WorkerHandover(factory, clock);
        var network = new DemoNetwork(factory, clock);
        var tick = 0;
        var registrations = new ServiceCollection().AddSingleton<TimeProvider>(clock)
            .AddSingleton<IGroupHandover>(handover)
            .AddSingleton<IRouteProbe>(network);
        foreach (var id in new[] { "south", "north", "middle" })
        {
            var location = new ServerSite(id, 1000, 1000) { Bandwidth = new() { RecoveryWindows = 2 } };
            registrations.AddScoped<IServerShell>(_ =>
                new ServerShell(location, new SiteTelemetry(id, clock, () => tick), factory));
        }
        registrations.AddInterfaceDbDynamicServers(new()
        {
            DrainTime = TimeSpan.FromMilliseconds(250),
            OperationTimeout = TimeSpan.FromSeconds(8)
        }, new() { InteractionRadius = 15 });

        await using var services = registrations.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });
        await using var scope = services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IDynamicServerManager>();
        var planner = scope.ServiceProvider.GetRequiredService<IPublicationPlanner>();
        await using var memory = new PlayerMemory();
        var delivered = 0;
        var lastTick = new Dictionary<string, int>();
        string[] expected = ["-", "north + south", "middle", "middle", "south", "south",
            "south", "middle", "middle", "south", "-", "-"];
        string[] reason = ["measuring", "regional groups", "ranges merge", "old servers retired",
            "middle upload drops", "middle retired", "South African pair remains", "queue at south",
            "first recovery reading", "south tested and restarted", "last players leave", "all servers retired"];

        for (tick = 1; tick <= expected.Length; tick++)
        {
            clock.Now += TimeSpan.FromMilliseconds(250);
            var players = new List<ServerPlayer>();
            var streams = new List<ServerStream>();
            void Pair(string region, int x)
            {
                players.Add(network.Player(region + "1", x));
                players.Add(network.Player(region + "2", x + 1));
                streams.Add(new(new(region + "1", region + "2", "movement"), 100, SharedPublication: true));
            }
            if (tick <= 10) Pair("za", 0);
            if (tick <= 6) Pair("eu", tick <= 2 ? 100 : 5);

            var update = await manager.ReconcileAsync(new(tick, [.. players], [.. streams]), ct);
            if (update != (tick == 1 ? GroupUpdate.Unmeasured : GroupUpdate.Applied))
                throw new InvalidOperationException($"Unexpected result {update} at tick {tick}.");

            var groups = manager.Current.Sessions;
            var hosts = groups.IsEmpty ? "-" : string.Join(" + ", groups.Select(g => g.HostId).Order(StringComparer.Ordinal));
            Console.WriteLine($"{tick,4}   {hosts,-20} {factory.Running,7}          {reason[tick - 1]}");
            if (hosts != expected[tick - 1]) throw new InvalidOperationException("Unexpected server assignment.");
            foreach (var group in groups)
            {
                var active = group.ServerLeaseId!.Value;
                var values = await factory.ReadAsync(active, group.Id, ct);
                foreach (var player in group.Members)
                {
                    if (values[player] != lastTick.GetValueOrDefault(player))
                        throw new InvalidOperationException("Lost state during handover.");
                    values[player] = lastTick[player] = tick;
                }
                await factory.WriteAsync(active, group.Id, values, ct);
            }
            if (update != GroupUpdate.Applied) continue;
            foreach (var stream in streams)
            {
                var flow = stream.Flow;
                var message = new Update(tick, tick * 10);
                await memory.SaveAndVerifyAsync(flow.Source, message);
                var branch = planner.PlanSingleUpload(flow.Source, flow.Stream, [flow.Destination]).Branches.Single();
                var received = await network.DeliverAsync(flow.Source, branch, message, ct);
                await memory.SaveAndVerifyAsync(flow.Destination, received);
                delivered++;
            }
        }
        if (factory.Starts != 6 || factory.Starts != factory.Exits || factory.Running != 0 || delivered != 14 || handover.Transfers != 14)
            throw new InvalidOperationException($"Unexpected totals. Started {factory.Starts}, stopped {factory.Exits}, " +
                $"running {factory.Running}, transfers {handover.Transfers}, deliveries {delivered}.");
        Console.WriteLine($"{factory.Starts} processes started and {factory.Exits} stopped, {handover.Transfers} player snapshots " +
            $"transferred, {delivered} recipient events verified.");
    }
}
