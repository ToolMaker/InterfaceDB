// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using InterfaceDB.Networking.DynamicServers;
using InterfaceDB.Networking.Routing;

namespace InterfaceDB.Development.Samples.Networking.DynamicServers;

internal interface IWorkers
{
    Task<Dictionary<string, int>> ReadAsync(Guid lease, Guid session, CancellationToken ct);
    Task WriteAsync(Guid lease, Guid session, Dictionary<string, int> values, CancellationToken ct);
    Task<Reply> ForwardAsync(string site, string previous, PublicationTarget[] targets, Update? data, CancellationToken ct);
}

internal sealed class WorkerFactory(TimeProvider clock) : IServerInstanceFactory, IWorkers
{
    private readonly ConcurrentDictionary<Guid, Worker> _live = new();
    public int Running => _live.Count;
    private int _starts;
    private int _exits;
    public int Starts => Volatile.Read(ref _starts);
    public int Exits => Volatile.Read(ref _exits);

    public async ValueTask<IServerInstance> CreateAsync(ServerSite site, Guid leaseId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(WorkerFactory).Assembly.Location);
        info.ArgumentList.Add("--worker");
        info.ArgumentList.Add(site.Id);
        info.ArgumentList.Add(leaseId.ToString("N"));
        var process = Process.Start(info) ?? throw new IOException("Unable to start a worker.");
        var worker = new Worker(this, site.Id, leaseId, process, clock);
        try
        {
            await worker.CallAsync(new("ready", clock.GetUtcNow(), leaseId), ct);
            if (!_live.TryAdd(leaseId, worker)) throw new IOException("Duplicate lease.");
            Interlocked.Increment(ref _starts);
            return worker;
        }
        catch
        {
            await worker.DisposeAsync();
            throw;
        }
    }

    public async Task<Dictionary<string, int>> ReadAsync(Guid lease, Guid session, CancellationToken ct) =>
        (await _live[lease].CallAsync(new("read", clock.GetUtcNow(), lease, Session: session), ct)).State!;

    public async Task WriteAsync(Guid lease, Guid session, Dictionary<string, int> values, CancellationToken ct)
    {
        var result = await _live[lease].CallAsync(new("write", clock.GetUtcNow(), lease,
            Session: session, State: values), ct);
        if (result.State is null || result.State.Count != values.Count ||
            values.Any(p => !result.State.TryGetValue(p.Key, out var value) || value != p.Value))
            throw new IOException("The worker did not confirm the complete group snapshot.");
    }

    public Task<Reply> ForwardAsync(string site, string previous, PublicationTarget[] targets, Update? data,
        CancellationToken ct)
    {
        var worker = _live.Values.Single(w => w.Site == site);
        return worker.CallAsync(new("forward", clock.GetUtcNow(), worker.Lease, Previous: previous,
            Targets: targets, Event: data), ct);
    }

    private sealed class Worker(WorkerFactory owner, string site, Guid lease, Process process, TimeProvider time)
        : IServerInstance
    {
        private readonly SemaphoreSlim _serial = new(1, 1);
        private bool _closed;
        public string Site { get; } = site;
        public Guid Lease { get; } = lease;

        public async ValueTask<RouteAcknowledgement> StageAsync(RouteStage stage, CancellationToken ct)
        {
            var reply = await CallAsync(new("stage", time.GetUtcNow(), Lease, stage.Route.Flow,
                stage.Route.Version, stage.Ticket, stage.RetainUntil), ct);
            return reply.Ack ?? throw new IOException("Worker did not acknowledge the route.");
        }

        public async Task<Reply> CallAsync(Request request, CancellationToken ct)
        {
            await _serial.WaitAsync(ct);
            try
            {
                if (_closed) throw new IOException("Worker retired.");
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
                var text = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
                var result = text is null ? null : JsonSerializer.Deserialize<Reply>(text);
                if (result?.Lease != Lease) throw new IOException("Missing worker response or wrong lease.");
                ct.ThrowIfCancellationRequested();
                return result;
            }
            finally { _serial.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            await _serial.WaitAsync();
            try
            {
                if (_closed) return;
                if (!process.HasExited)
                {
                    process.StandardInput.Close();
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                process.Dispose();
                _closed = true;
                if (owner._live.TryRemove(Lease, out _)) Interlocked.Increment(ref owner._exits);
            }
            finally { _serial.Release(); }
        }
    }
}
