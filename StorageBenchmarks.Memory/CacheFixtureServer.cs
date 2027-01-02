// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Repositories.Adapters.Memory;

namespace InterfaceDB.Development.Benchmarks.Memory;

// Benchmark fixture only. Loopback inside an isolated Docker network namespace, one synthetic
// dataset and no access to application folders. Does not implement InterfaceDB's wire protocol.
internal static class CacheFixtureServer
{
    internal static async Task Run(string profile)
    {
        bool reuse = Environment.GetEnvironmentVariable("IDB_FIXTURE_SCALAR_CACHE") == "1";
        var cache = reuse ? StorageObjectCacheMode.StrongObject : StorageObjectCacheMode.MetadataOnly;
        if (profile == "Indexed")
        {
            await using var db = await Targets.Open<IIndexed>("/data", MemoryWriteMode.MemoryOnly, cache, reuseScalarSnapshots: reuse);
            await Serve(db, new JsonItem(), Targets.Queries(db));
        }
        else
        {
            var mode = Enum.Parse<MemoryWriteMode>(profile);
            await using var db = await Targets.Open<IItem>("/data", mode, cache, reuseScalarSnapshots: reuse);
            await Serve(db, CachePayloads.Packed, null);
        }
    }

    private static async Task Serve<T>(RepositoryTarget<T> target, ICachePayload<T> codec, IQueries? queries)
        where T : class, IFixtureModel, IStoredContract<T>
    {
        using var certificate = X509Certificate2.CreateFromPemFile("/lab/cert.pem", "/lab/key.pem");
        byte[] secret = File.ReadAllBytes("/lab/secret");
        var handler = new CacheFixture<T>(target, codec, queries);
        using var listener = new TcpListener(IPAddress.Loopback, 6379);
        listener.Start(8);
        Console.WriteLine("Fixture ready");
        using var slots = new SemaphoreSlim(8, 8);
        while (true)
        {
            await slots.WaitAsync();
            var connection = await listener.AcceptTcpClientAsync();
            _ = Handle(connection);
        }

        async Task Handle(TcpClient connection)
        {
            try
            {
                connection.NoDelay = true;
                await using var stream = new SslStream(connection.GetStream());
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                });
                await using var channel = new RespConnection(connection, stream);
                if (await channel.Receive() is not { Items: [var auth, var pass] } || auth.Text != "AUTH"
                    || !CryptographicOperations.FixedTimeEquals(pass.Bytes, secret))
                {
                    await channel.Send(Reply.Denied);
                    return;
                }
                await channel.Send(Reply.Ok);
                while (await channel.Receive() is { } data)
                    await channel.Send(await handler.Execute(data.Items));
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Fixture request failed: {error.GetType().Name} {error.StackTrace}");
            }
            finally { connection.Dispose(); slots.Release(); }
        }
    }
}

internal sealed class CacheFixture<T>(ITarget<T> db, ICachePayload<T> codec, IQueries? queries)
    where T : class, IFixtureModel, IStoredContract<T>
{
    private static string Key(Reply word)
    {
        string key = word.Text;
        if (key.Length != 7 || key[0] != 'k' || key.AsSpan(1).ContainsAnyExceptInRange('0', '9'))
            throw new InvalidDataException("Not a fixture key.");
        return key;
    }

    private async ValueTask<T> Bind(Reply key, Reply body)
    {
        var item = codec.Decode(body.Bytes);
        if (item.Values().Id != Key(key) || item.Values().Version is not (1 or 2)) throw new InvalidDataException("Incorrect fixture identity.");
        // The server owns every envelope. Updates pay for the actual current object lookup.
        if (item.Values().Version == 2)
        {
            var current = await db.Get(item.Values().Id);
            if (current?.Values().Version != 1 || item is not IFixtureEdit<T> edit) throw new InvalidDataException("Unexpected revision.");
            edit.Attach(current);
        }
        return item;
    }

    internal async ValueTask<Reply> Execute(Reply[] words)
    {
        if (words.Length is < 1 or > 512) throw new InvalidDataException();
        switch (words[0].Text)
        {
            case "PING": return Reply.Status("PONG");
            case "IDB.BYTES": return Reply.Integer(GC.GetTotalMemory(true));
            case "IDB.PENDING": return Reply.Integer(db.Pending ?? 0);
            case "IDB.FLUSH": await db.Flush(); return Reply.Ok;
            case "SET" when !codec.Json && words.Length == 3:
            case "JSON.SET" when codec.Json && words.Length == 4 && words[2].Text == "$":
                await db.Put(await Bind(words[1], words[^1]));
                return Reply.Ok;
            case "MSET" when !codec.Json:
            case "JSON.MSET" when codec.Json:
                int width = codec.Json ? 3 : 2;
                int count = (words.Length - 1) / width;
                if (count is < 1 or > 128 || words.Length != count * width + 1) throw new InvalidDataException();
                var batch = new T[count];
                for (int i = 0; i < count; i++)
                {
                    if (codec.Json && words[2 + width * i].Text != "$") throw new InvalidDataException();
                    batch[i] = await Bind(words[1 + width * i], words[width * (i + 1)]);
                }
                await db.PutMany(batch);
                return Reply.Ok;
            case "GET" when !codec.Json && words.Length == 2:
            case "JSON.GET" when codec.Json && words.Length == 2:
                var hit = await db.Get(Key(words[1]));
                return Reply.Bulk(hit is null ? null : codec.Encode(hit));
            case "MGET" when !codec.Json:
            case "JSON.MGET" when codec.Json && words[^1].Text == "$":
                var keys = words[1..(codec.Json ? words.Length - 1 : words.Length)].Select(Key).ToArray();
                if (keys.Length is < 1 or > 128) throw new InvalidDataException();
                var values = await db.GetMany(keys);
                return Reply.List(Array.ConvertAll(values, row => Reply.Bulk(codec.Json
                    ? CacheProtocol.WrapJson(codec.Encode(row)) : codec.Encode(row))));
            case "DEL" when words.Length == 2:
                var current = await db.Get(Key(words[1]));
                if (current is null) return Reply.Integer(0);
                await db.Delete(current);
                return Reply.Integer(1);
            case "FT.CREATE" when queries is not null:
                if (!words.Select(x => x.Text).SequenceEqual(CacheProtocol.Create)) throw new InvalidDataException();
                queries.CheckPlans();
                return Reply.Ok;
            case "FT.SEARCH" when queries is not null:
                var args = Array.ConvertAll(words, w => w.Text);
                var query = Query.All.Single(q => CacheProtocol.Search(q).SequenceEqual(args));
                var found = await queries.Search(query);
                var result = new Reply[1 + found.Length * 2];
                result[0] = Reply.Integer(found.Length);
                for (int i = 0; i < found.Length; i++)
                {
                    result[1 + i * 2] = Reply.Bulk(CacheProtocol.Word(found[i].Id));
                    result[2 + i * 2] = Reply.List([Reply.Bulk("$"u8.ToArray()), Reply.Bulk(codec.Encode((T)found[i]))]);
                }
                return Reply.List(result);
            default: throw new InvalidDataException("Command is outside the fixture.");
        }
    }
}
