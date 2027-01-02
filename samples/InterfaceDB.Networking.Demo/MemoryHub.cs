// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text.Json;
using System.Threading.Channels;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.P2P;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Samples.Networking;

[StorageScope(VersionTag = "1.0.0")]
public interface IPositionEvent : IStoredContract<IPositionEvent>
{
    [SearchIndex] int Tick { get; set; }
    int X { get; set; }
}

public sealed class PositionEvent : IPositionEvent
{
    public int Tick { get; set; }
    public int X { get; set; }
    public IObjectEnvelope<IPositionEvent>? Envelope { get; private set; }
}

/// <summary>Real local memory repositories and notifications, synthetic transport and link loads.
/// One author publishes immutable events. Only the author subscribes to local writes.</summary>
internal static class MemoryHub
{
    private const string Stream = "movement";
    private const string Source = "player";
    private readonly record struct Position(int Tick, int X);

    private static ServiceProvider CreatePlayer() => new ServiceCollection()
        .AddMemoryRepository<IPositionEvent>(Stream,
            storagePolicy: StoragePolicy.Default with { RepositoryNotifications = new() })
        .BuildServiceProvider();

    public static async Task RunAsync()
    {
        var clock = new TraceClock();
        using var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<IRouteProbe, TraceProbe>()
            .AddInterfaceDbP2PNetworking()
            .BuildServiceProvider();
        var topology = services.GetRequiredService<INetworkTopology>();
        var publications = services.GetRequiredService<IPublicationPlanner>();
        var monitor = services.GetRequiredService<IRelayBandwidthMonitor>();
        var controller = services.GetRequiredService<IRouteController>();
        var tables = new Dictionary<string, ForwardingTable>();

        ForwardingTable Table(string id) => tables[id] = new(id, clock: clock);
        topology.Register(new(Source), Table(Source));
        topology.Register(new("edge")
        {
            Relay = RelayRole.Infrastructure,
            SpareUploadKbps = 3000,
            SpareDownloadKbps = 3000
        }, Table("edge"));
        var peer = monitor.RegisterMeasured(new("peer")
        {
            Relay = RelayRole.Peer,
            SpareUploadKbps = 1000,
            SpareDownloadKbps = 1000
        }, Table("peer"));

        await using var sender = CreatePlayer();
        var receivers = Enumerable.Range(1, 4).ToDictionary(i => $"subscriber-{i}", _ => CreatePlayer());
        try
        {
            foreach (var id in receivers.Keys)
            {
                topology.Register(new(id), Table(id));
                topology.Track(new(new(Source, id, Stream))
                {
                    Policy = RoutingPolicies.RealTime,
                    RequiredKbps = 100,
                    AllowPeers = true,
                    RequireRelay = true,
                    SharedPublication = true
                });
            }

            var events = Channel.CreateBounded<Position>(4);
            var changes = sender.GetRequiredKeyedService<IRepositoryNotifications<IPositionEvent>>(Stream);
            using var created = changes.SubscribeCreated(e => events.Writer.WriteAsync(new(e.Tick, e.X)));
            await created.Ready;
            var local = sender.GetRequiredKeyedService<IRepository<IPositionEvent>>(Stream);
            var sampler = new RelayTrafficSampler(clock);

            void Sample(bool queueing = false)
            {
                // Simulated link counters. In a transport use newly acknowledged and received bytes.
                sampler.AcknowledgeUpload(31_250);
                sampler.ReceiveDownload(31_250);
                clock.Advance(TimeSpan.FromMilliseconds(250));
                var window = sampler.Capture(upload: new(QueueDelay: TimeSpan.FromMilliseconds(queueing ? 35 : 1)));
                if (!monitor.Report(peer, window)) throw new InvalidOperationException("Stale counter sample.");
            }

            var payloadCopies = 0;
            var deliveries = 0;
            async Task SendAsync(string previous, PublicationBranch branch, byte[] payload)
            {
                if (previous == Source) payloadCopies++;
                var plan = tables[branch.NextHop].PlanForwarding(previous, branch.Targets);
                if (!plan.Unavailable.IsEmpty) throw new InvalidOperationException("Invalid publication header.");
                if (plan.DeliverLocally)
                {
                    var data = JsonSerializer.Deserialize<Position>(payload);
                    var receiver = receivers[branch.NextHop].GetRequiredKeyedService<IRepository<IPositionEvent>>(Stream);
                    await receiver.SaveAsync(new PositionEvent { Tick = data.Tick, X = data.X });
                    deliveries++;
                }
                foreach (var onward in plan.Branches) await SendAsync(branch.NextHop, onward, payload);
            }

            Sample();
            Sample();
            Sample();
            await controller.RefreshAllAsync();
            Console.WriteLine();
            Console.WriteLine("Memory DB | one publisher, four subscribers, one payload upload per event");
            for (var tick = 1; tick <= 7; tick++)
            {
                if (tick == 2) Sample(queueing: true);
                if (tick is >= 3 and <= 6)
                {
                    Sample();
                    await controller.RefreshAllAsync();
                }
                if (tick == 7) topology.RemoveNode("peer");

                await local.SaveAsync(new PositionEvent { Tick = tick, X = tick * 10 });
                var update = await events.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                var plan = publications.PlanSingleUpload(Source, Stream, receivers.Keys);
                var selected = plan.Branches.Single();
                if (update.Tick != tick || !plan.Unavailable.IsEmpty ||
                    selected.NextHop != (tick is 1 or 6 ? "peer" : "edge"))
                    throw new InvalidOperationException("Unexpected forwarding decision.");
                await SendAsync(Source, selected, JsonSerializer.SerializeToUtf8Bytes(update));
                foreach (var receiver in receivers.Values)
                {
                    var store = receiver.GetRequiredKeyedService<IRepository<IPositionEvent>>(Stream);
                    var saved = await store.QuerySingleAsync(e => e.Tick == update.Tick);
                    if (saved.X != update.X) throw new InvalidOperationException("Incorrect copied event.");
                }
                Console.WriteLine($"Tick {tick} via {selected.NextHop} to {selected.Targets.Length} stores");
            }
            if (deliveries != 28 || payloadCopies != 7) throw new InvalidOperationException("Unexpected fan-out.");
            Console.WriteLine($"{payloadCopies} payload uploads, {deliveries} verified memory deliveries.");
        }
        finally
        {
            foreach (var receiver in receivers.Values) await receiver.DisposeAsync();
        }
    }

    private sealed class TraceClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_ticks);
        public void Advance(TimeSpan interval) => _ticks += interval.Ticks;
    }
}
