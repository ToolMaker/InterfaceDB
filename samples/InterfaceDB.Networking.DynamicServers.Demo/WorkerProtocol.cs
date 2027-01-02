// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text.Json;
using InterfaceDB.Networking.Routing;

namespace InterfaceDB.Development.Samples.Networking.DynamicServers;

// This demo uses private parent/child pipes on one machine. No shell commands, ports,
// discovery service or external cloud credentials are needed.
internal sealed record Update(int Tick, int X);
internal sealed record Request(string Action, DateTimeOffset Now, Guid Lease, NetworkFlow? Flow = null,
    long Version = 0, Guid Ticket = default, DateTimeOffset Until = default, string? Previous = null,
    PublicationTarget[]? Targets = null, Guid Session = default, Dictionary<string, int>? State = null,
    Update? Event = null);

internal sealed record Reply(Guid Lease, RouteAcknowledgement? Ack = null, PublicationPlan? Plan = null,
    Dictionary<string, int>? State = null, Update? Event = null);

internal sealed class TraceClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow() => Now;
}

internal static class WorkerProtocol
{
    public static async Task ServeAsync(string site, Guid lease)
    {
        var clock = new TraceClock();
        var routes = new ForwardingTable(site, clock: clock);
        var groups = new Dictionary<Guid, Dictionary<string, int>>();
        while (await Console.In.ReadLineAsync() is { } line)
        {
            var request = JsonSerializer.Deserialize<Request>(line) ?? throw new IOException("Missing request.");
            if (request.Lease != lease) throw new IOException("Stale lease.");
            clock.Now = request.Now;
            var response = new Reply(lease);
            switch (request.Action)
            {
                case "ready":
                    break;
                case "stage":
                    var path = new NetworkRoute(request.Flow!, request.Version, [site]);
                    var ack = await routes.StageAsync(new(path, request.Ticket, request.Until));
                    response = response with { Ack = ack };
                    break;
                case "forward":
                    var plan = routes.PlanForwarding(request.Previous!, request.Targets!);
                    response = response with { Plan = plan, Event = request.Event };
                    break;
                case "read":
                    response = response with { State = groups[request.Session] };
                    break;
                case "write":
                    groups[request.Session] = request.State!;
                    response = response with { State = groups[request.Session] };
                    break;
                default:
                    throw new IOException("Unexpected demo request.");
            }
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(response));
        }
    }
}
