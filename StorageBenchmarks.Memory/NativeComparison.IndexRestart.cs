// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;

namespace InterfaceDB.Development.Benchmarks.Memory;

internal static partial class NativeComparison
{
    // All business operations, including seeding, go through the typed TLS repository.
    // Only the test counter sits between the host and its authoritative storage.
    private sealed class IndexReadCounter(IEncodedEnvelopeStore inner) : IEncodedEnvelopeStore
    {
        private int _pages;
        private int _changes;
        public int Pages => Volatile.Read(ref _pages);
        public int Changes => Volatile.Read(ref _changes);
        public EncodedStoreCapabilities Capabilities => inner.Capabilities;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken cancellationToken)
        {
            if (request.Command == EncodedStoreCommand.Enumerate) Interlocked.Increment(ref _pages);
            if (request.Command == EncodedStoreCommand.Changes) Interlocked.Increment(ref _changes);
            return inner.ExecuteAsync(request, cancellationToken);
        }
    }

    private static async Task IndexRestart(string root, int n, string output, TcpStoreHostOptions options,
        Func<ValueTask<SegmentCoreEncodedEnvelopeStore>> openStorage,
        Func<IEncodedEnvelopeStore, TcpSearchIndexPersistence?, TcpStoreRegistration> register,
        Func<int, TcpRepository<IIndexed>> connect, Func<int> logins, CancellationToken token)
    {
        using var indexKey = new Key();
        var events = new ConcurrentQueue<TcpSearchIndexCheckpointEvent>();
        var values = Enumerable.Range(0, n).Select(i => Data.Create<Indexed>(i)).ToArray();
        var checks = Query.All.Select(q => (q.Name, q.Filter,
            Expected: values.Where(q.Filter.Compile()).ToDictionary(x => x.Id, x => x.Values()))).ToArray();
        var cacheRoot = Path.Combine(root, "local-index");
        TcpSearchIndexPersistence Cache(ITcpSearchIndexStore backing) => new()
        {
            Store = backing, KeyProvider = indexKey, DatasetVersion = "restart-v1",
            SearchIndexStartup = InterfaceDB.Engine.Indexes.IndexStartupStrategy.ValidateAndRepair,
            WriteBehindInterval = TimeSpan.FromHours(1), OnCheckpoint = events.Enqueue
        };
        double checkpointAndStopMs;
        await using (var data = await openStorage())
        await using (var local = await SegmentCoreSearchIndexStore.OpenAsync(cacheRoot, cancellationToken: token))
        {
            var server = await TcpStoreHost.StartAsync(options with { Stores = [register(data, Cache(local))] });
            try
            {
                await using var client = connect(server.LocalEndPoint.Port);
                await client.InitializeAsync(token);
                foreach (var batch in Enumerable.Range(0, n).Select(i => Data.Create<Indexed>(i)).Chunk(200))
                    if ((await client.SaveManyAsync(batch, token)).Count != batch.Length)
                        throw new InvalidDataException("Incomplete restart fixture.");
                foreach (var check in checks)
                    Data.CheckSet(await client.SearchManyAsync(check.Filter, token).ToArrayAsync(token), check.Expected);
            }
            finally
            {
                var start = Stopwatch.GetTimestamp();
                await server.DisposeAsync();
                checkpointAndStopMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
        }
        if (events.Count(e => e == TcpSearchIndexCheckpointEvent.Saved) != 1)
            throw new InvalidDataException("Expected one coalesced durable checkpoint.");

        async Task<object> MeasureAsync(bool restore)
        {
            events.Clear();
            int before = logins();
            long start = Stopwatch.GetTimestamp();
            await using var data = await openStorage();
            var counter = new IndexReadCounter(data);
            await using var local = restore
                ? await SegmentCoreSearchIndexStore.OpenAsync(cacheRoot, cancellationToken: token) : null;
            await using var server = await TcpStoreHost.StartAsync(options with
            {
                Stores = [register(counter, local is null ? null : Cache(local))]
            });
            var open = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            await using var client = connect(server.LocalEndPoint.Port);
            var init = Stopwatch.GetTimestamp();
            await client.InitializeAsync(token);
            var login = Stopwatch.GetElapsedTime(init).TotalMilliseconds;
            int pages = counter.Pages;
            int windows = counter.Changes;
            var first = Stopwatch.GetTimestamp();
            var actual = await client.SearchManyAsync(checks[0].Filter, token).ToArrayAsync(token);
            var firstMs = Stopwatch.GetElapsedTime(first).TotalMilliseconds;
            var total = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Data.CheckSet(actual, checks[0].Expected);
            var enumerations = counter.Pages - pages;
            var changes = counter.Changes - windows;
            if (restore != events.Contains(TcpSearchIndexCheckpointEvent.Restored)
                || (enumerations == 0) != restore || changes == 0)
                throw new InvalidDataException("The first query did not use the intended server index path.");
            var warm = new Dictionary<string, double>();
            foreach (var check in checks)
            {
                long t = Stopwatch.GetTimestamp();
                var rows = await client.SearchManyAsync(check.Filter, token).ToArrayAsync(token);
                warm.Add(check.Name, Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                Data.CheckSet(rows, check.Expected);
            }
            if (logins() - before != 1 || counter.Pages - pages != enumerations)
                throw new InvalidDataException("Unexpected login or scan during index reuse.");
            return new
            {
                StoreAndListenerMs = open, ClientAndPasswordLoginMs = login, FirstExactQueryMs = firstMs,
                OpenToFirstResultMs = total, FirstQueryEnumerationPages = enumerations,
                FirstQueryChangeWindows = changes, LoginCount = logins() - before, WarmQueryMs = warm
            };
        }

        // Exercise the restore path once before timing, just as seeding exercises the normal build.
        _ = await MeasureAsync(true);
        var rebuild = await MeasureAsync(false);
        var restored = await MeasureAsync(true);
        var bytes = Directory.EnumerateFiles(cacheRoot, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);
        Directory.CreateDirectory(output);
        await using var file = new FileStream(Path.Combine(output, "index-restart.json"), FileMode.CreateNew);
        await JsonSerializer.SerializeAsync(file, new
        {
            Records = n, Transport = "Typed TCP loopback TLS, password login, shared data, MessagePack, SegmentCore",
            Measurement = "Single in-process host and store reopen per mode, OS cache warm. Account service remains open.",
            Checks = checks.ToDictionary(c => c.Name, c => c.Expected.Count),
            CheckpointAndHostStopMs = checkpointAndStopMs, IndexDirectoryLogicalBytes = bytes,
            MemoryRebuild = rebuild, LocalCheckpoint = restored
        }, new JsonSerializerOptions { WriteIndented = true }, token);
    }
}
