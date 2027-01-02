// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using static InterfaceDB.Development.Benchmarks.Memory.CacheProtocol;

namespace InterfaceDB.Development.Benchmarks.Memory;

internal interface IWorkerSelection { void BindWorker(int worker); }
internal interface IRoundTripProbe { ValueTask Ping(); }
internal interface IRemoteDelivery { ValueTask<long?> PendingChanges(); }

internal enum HostKind { InterfaceDB, Redis, Valkey, Garnet }
internal enum StorageKind { MemoryOnly, Indexed, WriteThrough, WriteBehind }

internal sealed record Scenario(HostKind Host, StorageKind Storage)
{
    public string Name => $"{Host}-{Storage}";
    public bool Persistent => Storage is StorageKind.WriteThrough or StorageKind.WriteBehind;
    public string? Barrier => !Persistent ? null : Host switch
    {
        HostKind.InterfaceDB => "pending count + FlushAsync + pending count",
        HostKind.Garnet => Storage == StorageKind.WriteThrough ? "AOF commit wait in reply" : "COMMITAOF",
        _ => "WAITAOF local on all four connections"
    };

    public static async Task Execute(bool verifyOnly, string scenario, int n, string output)
    {
        var names = scenario.Split('-');
        var profile = new Scenario(Enum.Parse<HostKind>(names[0]), Enum.Parse<StorageKind>(names[1]));
        using var timer = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        // A blocked server cannot hang a validation or benchmark process indefinitely.
        using var timeout = timer.Token.Register(() => Environment.Exit(124));
        if (profile.Storage == StorageKind.Indexed)
        {
            if (verifyOnly) throw new InvalidOperationException();
            await Execute<IIndexed>(profile, n, output, false, new JsonItem(), i => Data.Create<Indexed>(i));
        }
        else await Execute<IItem>(profile, n, output, verifyOnly, CachePayloads.Packed, i => Data.Create<Item>(i));
    }

    private static async Task Execute<T>(Scenario profile, int n, string output, bool verifyOnly,
        ICachePayload<T> codec, Func<int, T> create) where T : class, IFixtureModel
    {
        var series = new Series(profile.Name, n) { Barrier = profile.Barrier,
            ScalarSnapshots = profile.Host == HostKind.InterfaceDB && File.Exists("/lab/scalar")
                && File.ReadAllText("/lab/scalar").Trim() == "1",
            DeliveryWindow = profile.Host == HostKind.InterfaceDB && profile.Persistent ? 128 : null,
            ProviderVersion = File.ReadAllText("/lab/version").Trim() };
        await using var client = await SharedCache<T>.Open(profile, codec, series);
        if (verifyOnly)
        {
            if (!profile.Persistent) throw new InvalidOperationException();
            var expected = Workload.FinalState(series);
            var result = new List<IFixtureModel>();
            foreach (var page in expected.Keys.Chunk(series.BatchSize)) result.AddRange(await client.GetMany(page));
            Data.CheckSet(result.ToArray(), expected);
            for (int i = expected.Count; i < n; i++)
                if (await client.Get(Data.Id(i)) is not null) throw new InvalidDataException("Delete did not survive.");
            foreach (var key in Enumerable.Range(800000, 32).Concat(Enumerable.Range(900000, 16)))
                if (await client.Get(Data.Id(key)) is not null) throw new InvalidDataException("Warm-up item survived.");
            series.Recovered = result.Count;
            series.Verified = result.Count;
            series.Save(Path.Combine(output, "restart"));
            return;
        }

        if (await client.Get(Data.Id(0)) is not null) throw new InvalidOperationException("Expected an empty server.");
        if (codec.Json) await client.CreateIndex();
        await Workload.Run(client, series, create, false, codec.Json ? client : null, profile.Persistent);
        series.Save(output);
    }
}

internal sealed class SharedCache<T>(Scenario scenario, ICachePayload<T> codec, RespConnection[] channels)
    : ITarget<T>, IWorkerSelection, IRemoteDelivery, IQueries, IRoundTripProbe where T : class, IFixtureModel
{
    private readonly AsyncLocal<int> _slot = new();
    public void BindWorker(int worker) => _slot.Value = worker;
    private RespConnection Current => channels[_slot.Value];
    private static long Number(Reply value) => long.Parse(value.Text, CultureInfo.InvariantCulture);

    internal static async Task<SharedCache<T>> Open(Scenario scenario, ICachePayload<T> codec, Series series)
    {
        using var certificate = X509CertificateLoader.LoadCertificateFromFile("/lab/cert.pem");
        byte[] secret = File.ReadAllBytes("/lab/secret");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(22));
        var connections = new List<RespConnection>();
        try
        {
            // Fail the comparison if this disposable host accepts unauthenticated reads.
            async ValueTask<RespConnection> WaitUntilReady()
            {
                while (true)
                {
                    try { return await RespConnection.Connect(certificate, deadline.Token); }
                    catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused)
                    {
                        await Task.Delay(100, deadline.Token);
                    }
                }
            }
            await using (var unauthenticated = await WaitUntilReady())
            {
                await unauthenticated.Send(Reply.List([Reply.Bulk("GET"u8.ToArray()), Reply.Bulk("k000000"u8.ToArray())]));
                var denied = await unauthenticated.Receive();
                if (denied?.Kind != '-' || !denied.Text.StartsWith("NOAUTH", StringComparison.Ordinal))
                    throw new InvalidDataException("No authentication challenge.");
            }
            long start = Stopwatch.GetTimestamp();
            for (int j = 0; j < 4; j++)
            {
                var connection = await RespConnection.Connect(certificate, deadline.Token);
                connections.Add(connection);
                (await connection.Call(["AUTH"u8.ToArray(), secret])).Expect("OK");
                (await connection.Call("PING")).Expect("PONG");
            }
            series.SetupMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return new(scenario, codec, [.. connections]);
        }
        catch
        {
            foreach (var channel in connections) await channel.DisposeAsync();
            throw;
        }
    }

    public async ValueTask Ping() => (await Current.Call("PING")).Expect("PONG");

    public async ValueTask Put(T item)
    {
        var key = Word(item.Values().Id);
        var data = codec.Encode(item);
        byte[][] request = codec.Json ? ["JSON.SET"u8.ToArray(), key, "$"u8.ToArray(), data] : ["SET"u8.ToArray(), key, data];
        (await Current.Call(request)).Expect("OK");
    }

    public async ValueTask PutMany(T[] items)
    {
        var request = new byte[1 + items.Length * (codec.Json ? 3 : 2)][];
        request[0] = Word(codec.Json ? "JSON.MSET" : "MSET");
        var index = 1;
        foreach (var value in items)
        {
            request[index++] = Word(value.Values().Id);
            if (codec.Json) request[index++] = "$"u8.ToArray();
            request[index++] = codec.Encode(value);
        }
        (await Current.Call(request)).Expect("OK");
    }

    public async ValueTask<T?> Get(string id)
    {
        var value = await Current.Call(codec.Json ? "JSON.GET" : "GET", id);
        return value.Missing ? null : codec.Decode(value.Bytes);
    }

    public async ValueTask<T[]> GetMany(string[] ids)
    {
        var request = new byte[ids.Length + (codec.Json ? 2 : 1)][];
        request[0] = Word(codec.Json ? "JSON.MGET" : "MGET");
        for (int i = 0; i < ids.Length; i++) request[i + 1] = Word(ids[i]);
        if (codec.Json) request[^1] = "$"u8.ToArray();
        var reply = (await Current.Call(request)).Items;
        if (reply.Length != ids.Length) throw new InvalidDataException("Incorrect page size.");
        return Array.ConvertAll(reply, r => codec.Decode(codec.Json ? UnwrapJson(r.Bytes) : r.Bytes));
    }

    public async ValueTask Delete(T item) => (await Current.Call("DEL", item.Values().Id)).Expect("1");
    internal async ValueTask CreateIndex() => (await Current.Call(CacheProtocol.Create)).Expect("OK");
    public async ValueTask<IIndexed[]> Search(Query query)
    {
        var reply = (await Current.Call(CacheProtocol.Search(query))).Items;
        var count = checked((int)Number(reply[0]));
        if (1 + 2 * count != reply.Length) throw new InvalidDataException("Truncated search result.");
        var matches = new IIndexed[count];
        for (int i = 0; i < count; i++)
        {
            var row = reply[2 * i + 2].Items;
            if (row[0].Text != "$") throw new InvalidDataException("Expected JSON.");
            var hit = (IIndexed)codec.Decode(row[1].Bytes);
            if (reply[2 * i + 1].Text != hit.Id) throw new InvalidDataException("Key mismatch.");
            matches[i] = hit;
        }
        return matches;
    }

    public async ValueTask<long?> PendingChanges() => scenario.Host == HostKind.InterfaceDB && scenario.Persistent
        ? Number(await Current.Call("IDB.PENDING")) : null;

    public async ValueTask Flush()
    {
        if (!scenario.Persistent) return;
        if (scenario.Host == HostKind.InterfaceDB)
        {
            (await Current.Call("IDB.FLUSH")).Expect("OK");
            if (await PendingChanges() != 0) throw new InvalidDataException("Queue did not drain.");
        }
        else if (scenario.Host == HostKind.Garnet)
        {
            if (scenario.Storage == StorageKind.WriteBehind) (await Current.Call("COMMITAOF")).Expect("AOF file committed");
        }
        else
        {
            // WAITAOF tracks each caller's own preceding writes.
            await Task.WhenAll(channels.Select(async c =>
            {
                var result = (await c.Call("WAITAOF", "1", "0", "15000")).Items;
                if (result.Length != 2 || Number(result[0]) != 1) throw new InvalidDataException("AOF timeout.");
            }));
        }
    }

    public async ValueTask<long?> ResidentBytes()
    {
        if (scenario.Host == HostKind.InterfaceDB) return Number(await Current.Call("IDB.BYTES"));
        if (scenario.Host == HostKind.Garnet) return null;
        var info = (await Current.Call("INFO", "memory")).Text;
        string? used = info.Split('\n').SingleOrDefault(line => line.StartsWith("used_memory:", StringComparison.Ordinal));
        return used is null ? null : long.Parse(used.Split(':')[1], CultureInfo.InvariantCulture);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var channel in channels) await channel.DisposeAsync();
    }
}
