using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Implementation.Extensions;
using Idb.Storage.AtlasCore;
using Idb.Storage.SegmentCore;
using Idb.Storage.SegmentCore.ObjectLog;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Idb.Libraries.Abstractions.Services.Serialization;
using Microsoft.Extensions.DependencyInjection;

// Application-level comparison: full repository/index/envelope path, not raw engine calls.
internal static class RepositorySqlComparison
{
    internal sealed record Metric(string Engine, string Cache, string Operation, int Records,
        int ResultCount, double[] SamplesMs, double AllocatedBytesPerOperation,
        double P50Ms, double P95Ms, double MeanMs);

    public static async Task RunAsync(string[] args)
    {
        string? Arg(string name) => ProductionGateOptions.ParseString(args, name);
        int Number(string name, int fallback) =>
            int.TryParse(Arg(name) ?? fallback.ToString(), out var result) && result > 0
                ? result : throw new ArgumentException(name);
        var records = Number("--records", 1000);
        var iterations = Number("--iterations", 50);
        var warmupMs = Arg("--warmup-ms") is null ? 0 : Number("--warmup-ms", 0);
        if (!Enum.TryParse<SegmentCorePrimaryIndexMode>(Arg("--primary-index") ?? "Automatic", true, out var primary)
            || !Enum.IsDefined(primary))
            throw new ArgumentException("--primary-index must be Automatic, Paged or Resident.");
        var readWindow = Number("--read-window-bytes", 4 * 1024 * 1024);
        if (!int.TryParse(Arg("--read-gap-bytes") ?? "65536", out var readGap) || readGap < 0 || readGap > readWindow)
            throw new ArgumentException("--read-gap-bytes must be nonnegative and at most the read window.");
        var readers = Number("--concurrent-readers", 1);
        if (readers > 64) throw new ArgumentException("--concurrent-readers must be in 1..64.");
        var batchSize = Number("--insert-batch", 1);
        var writers = Number("--concurrent-writers", 1);
        var seedBatch = Number("--seed-batch", 1);
        var keyPrefixes = Number("--key-prefixes", 1);
        if (keyPrefixes > 100 || seedBatch > 256 || (seedBatch > 1 && (batchSize > 1 || writers > 1 || records % seedBatch != 0)))
            throw new ArgumentException("Use at most 100 key prefixes. Seed batches must divide the record count, be at most 256 and run outside insert-only mode.");
        if (batchSize > 256 || writers > 32 || (batchSize > 1 && writers > 1) || records % Math.Max(writers, batchSize) != 0)
            throw new ArgumentException("Use one insert mode, with groups dividing the record count. Batch maximum 256, writer maximum 32.");
        var mutations = Math.Min(records, Number("--mutation-limit", 1000));
        var caches = (Arg("--cache") ?? "MetadataOnly,StrongObject,WeakObject").Split(',')
            .Select(value => Enum.Parse<StorageObjectCacheMode>(value, true)).ToArray();
        var output = Path.GetFullPath(Arg("--output") ?? "sql-comparison.json");
        var label = Arg("--label") ?? "current";
        var reverse = args.Contains("--reverse");
        var onlyInterfaceDb = args.Contains("--only-interfacedb");
        if (onlyInterfaceDb && args.Contains("--include-sqlserver"))
            throw new ArgumentException("--only-interfacedb cannot be combined with --include-sqlserver.");
        var queriesOnly = args.Contains("--queries-only");
        var readProbes = args.Contains("--read-probes");
        var retainCacheObjects = args.Contains("--retain-cache-objects");
        if (retainCacheObjects && !queriesOnly)
            throw new ArgumentException("--retain-cache-objects requires --queries-only; retained drafts must not affect mutation workloads.");
        var compareOrdinalStrings = args.Contains("--compare-ordinal-strings");
        var skipFile = args.Contains("--skip-file");
        var includeAtlas = args.Contains("--include-atlas");
        var skipSegment = args.Contains("--skip-segment");
        var measureSnapshot = args.Contains("--measure-snapshot");
        var compareSerializers = args.Contains("--compare-serializers");
        var protobufOnly = args.Contains("--protobuf");
        if (compareSerializers && protobufOnly)
            throw new ArgumentException("Choose --compare-serializers for both formats or --protobuf for Protobuf only.");
        var includeSqlDapper = args.Contains("--include-sqlserver-dapper");
        if (includeSqlDapper && !args.Contains("--include-sqlserver"))
            throw new ArgumentException("--include-sqlserver-dapper requires --include-sqlserver.");
        if (skipSegment && skipFile && !includeAtlas && (onlyInterfaceDb || compareSerializers || protobufOnly))
            throw new ArgumentException("Select at least one repository for the comparison.");
        if (!Enum.TryParse<ObjectLogDurabilityStrategy>(Arg("--segment-durability") ?? "ExplicitFlush", true, out var segmentDurability)
            || !Enum.IsDefined(segmentDurability))
            throw new ArgumentException("--segment-durability must be ExplicitFlush or WriteThrough.");
        var queryKinds = Enum.GetValues<GateQueryKind>();
        if (Arg("--query-kind") is { } requestedQuery)
        {
            if (!Enum.TryParse<GateQueryKind>(requestedQuery, true, out var queryKind) || !Enum.IsDefined(queryKind))
                throw new ArgumentException("--query-kind must name a GateQueryKind.");
            queryKinds = [queryKind];
        }
        var root = Path.Combine(Path.GetTempPath(), "InterfaceDbSqlComparison", Guid.NewGuid().ToString("N"));
        // Keep key length and all searchable fields constant while varying the first
        // three UTF-8 bytes. With one prefix, retain the original fixture byte for byte.
        var source = Enumerable.Range(0, records).Select(index => keyPrefixes == 1
            ? GateRecord.Create(index)
            : GateRecord.Create(index, FormattableString.Invariant($"p{index % keyPrefixes:D2}"))).ToArray();
        var metrics = new List<Metric>();
        var storage = new List<object>();
        var queryPlans = new List<object>();
        var failures = new List<string>();
        var started = DateTimeOffset.UtcNow;
        string? sqlServerVersion = null;
        string? sqlServerDurability = null;
        var factories = new List<Func<IProductionGateStore>>();
        foreach (var cache in caches)
        {
            if (!skipFile)
            {
                if (!protobufOnly)
                    factories.Add(() => new InterfaceDbGateStore(Path.Combine(root, $"file-{cache}"),
                        cache, StorageDurabilityMode.Durable));
                if (compareSerializers || protobufOnly)
                    factories.Add(() => new InterfaceDbGateStore(Path.Combine(root, $"file-{cache}-protobuf"),
                        cache, StorageDurabilityMode.Durable, engineName: "InterfaceDB Protobuf",
                        serializerFactory: GateSerializers.CreateProtobuf));
            }
            if (!skipSegment)
            {
                if (!protobufOnly) factories.Add(() => CreateSegmentStore(cache, protobuf: false));
                if (compareSerializers || protobufOnly) factories.Add(() => CreateSegmentStore(cache, protobuf: true));
            }
            if (includeAtlas)
            {
                if (!protobufOnly) factories.Add(() => CreateAtlasStore(cache, protobuf: false));
                if (compareSerializers || protobufOnly) factories.Add(() => CreateAtlasStore(cache, protobuf: true));
            }
        }

        InterfaceDbGateStore CreateAtlasStore(StorageObjectCacheMode cache, bool protobuf) =>
            new(Path.Combine(root, $"atlas-{cache}-{(protobuf ? "protobuf" : "messagepack")}"),
                cache, StorageDurabilityMode.Durable, register: (services, options) =>
                    services.AddAtlasCoreRepository<IProductionGateRecord>(options,
                        new AtlasCoreRepositoryOptions
                        {
                            HardwareProfile = StorageHardwareProfile.Custom,
                            EnableBackgroundMaintenance = false,
                            StoreOptions = new AtlasCoreOptions
                            {
                                TransactionProtocol = AtlasCoreTransactionProtocol.MutationWriteAheadLog,
                                MaximumReadGapBytes = readGap, MaximumReadWindowBytes = readWindow,
                                DurabilityStrategy = segmentDurability == ObjectLogDurabilityStrategy.WriteThrough
                                    ? AtlasCoreDurabilityStrategy.WriteThrough
                                    : AtlasCoreDurabilityStrategy.ExplicitFlush
                            }
                        }, storageIdentityFactory: new ProductionGateIdentityFactory(options)),
                engineName: protobuf ? "InterfaceDB Atlas Protobuf" : "InterfaceDB Atlas",
                repositoryType: ContractRepositoryType.AtlasCore, serializerFactory: protobuf ? GateSerializers.CreateProtobuf : null);

        InterfaceDbGateStore CreateSegmentStore(StorageObjectCacheMode cache, bool protobuf) =>
            new(Path.Combine(root, $"segment-{cache}-{(protobuf ? "protobuf" : "messagepack")}"),
                cache, StorageDurabilityMode.Durable, register: (services, options) =>
                {
                    services.AddSegmentCoreRepository<IProductionGateRecord>(options,
                        new SegmentCoreRepositoryOptions
                        {
                            HardwareProfile = StorageHardwareProfile.Custom,
                            EnableBackgroundMaintenance = false,
                            StoreOptions = new SegmentCoreOptions
                            {
                                TransactionProtocol = SegmentCoreTransactionProtocol.MutationWriteAheadLog,
                                ReadOptions = new() { MaximumReadGapBytes = readGap, MaximumReadWindowBytes = readWindow },
                                PrimaryIndexOptions = new() { Mode = primary },
                                LogOptions = new StripedObjectLogProbeOptions
                                {
                                    StripeCount = 4,
                                    DurabilityStrategy = segmentDurability
                                }
                            }
                        }, storageIdentityFactory: new ProductionGateIdentityFactory(options));
                },
                engineName: protobuf ? "InterfaceDB SegmentCore Protobuf" : "InterfaceDB SegmentCore",
                repositoryType: ContractRepositoryType.SegmentCore, serializerFactory: protobuf ? GateSerializers.CreateProtobuf : null);
        if (!onlyInterfaceDb)
        {
            factories.Add(() => new SqliteGateStore(Path.Combine(root, "direct.db"),
                StorageDurabilityMode.Durable, SqliteClientKind.MicrosoftDataSqlite, indexedRangeAndPrefix: true));
            factories.Add(() => new SqliteGateStore(Path.Combine(root, "dapper.db"),
                StorageDurabilityMode.Durable, SqliteClientKind.Dapper, indexedRangeAndPrefix: true));
        }
        if (args.Contains("--include-sqlserver"))
        {
            var connectionString = TransactionBenchmarks.EnsureConfigurationInitialized()["Benchmarks:SqlServer:ConnectionString"]
                ?? throw new InvalidOperationException("SQL Server connection is not configured.");
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion')) + ' / ' + CONVERT(nvarchar(128),SERVERPROPERTY('Edition'))";
            sqlServerVersion = Convert.ToString(await command.ExecuteScalarAsync());
            command.CommandText = "SELECT delayed_durability_desc FROM sys.databases WHERE database_id = DB_ID()";
            sqlServerDurability = Convert.ToString(await command.ExecuteScalarAsync());
            if (!string.Equals(sqlServerDurability, "DISABLED", StringComparison.Ordinal))
                throw new InvalidOperationException("The durable comparison requires SQL Server delayed durability to be disabled.");
            factories.Add(() => new SqlServerGateStore(connectionString, dropOnDispose: true, indexAge: true));
            if (includeSqlDapper)
                factories.Add(() => new SqlServerGateStore(connectionString, dropOnDispose: true, indexAge: true, useDapper: true));
        }
        if (reverse) factories.Reverse();
        Directory.CreateDirectory(root);
        try
        {
            foreach (var factory in factories)
            {
                await using var store = factory();
                Console.WriteLine($"{label}: {store.EngineName}/{store.CacheModeName}, {records} records");
                try { await MeasureStoreAsync(store); }
                catch (Exception exception)
                {
                    failures.Add($"{store.EngineName}/{store.CacheModeName}: {exception.GetType().Name}: {exception.Message}");
                    Console.Error.WriteLine(failures[^1]);
                    throw;
                }
            }
        }
        finally
        {
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            var assemblies = new[] { typeof(RepositorySqlComparison).Assembly, typeof(AtlasCoreOptions).Assembly,
                typeof(Idb.Libraries.Abstractions.Services.Repository.IRepository<>).Assembly,
                typeof(SegmentCoreOptions).Assembly, typeof(SqliteConnection).Assembly,
                typeof(Dapper.SqlMapper).Assembly, typeof(SqlConnection).Assembly,
                typeof(Idb.Serialization.Protobuf.ProtobufObjectSerializer<>).Assembly,
                typeof(ProtoBuf.Meta.RuntimeTypeModel).Assembly,
                typeof(MessagePack.MessagePackSerializer).Assembly }.Distinct()
                .ToDictionary(assembly => assembly.GetName().Name!,
                    assembly => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location))));
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
            {
                Label = label, StartedUtc = started, CompletedUtc = DateTimeOffset.UtcNow,
                Runtime = RuntimeInformation.FrameworkDescription, OS = RuntimeInformation.OSDescription,
                Records = records, Iterations = iterations, MutationLimit = mutations,
                WarmupMs = warmupMs, ConcurrentReaders = readers,
                MaximumReadGapBytes = readGap, MaximumReadWindowBytes = readWindow,
                SegmentPrimaryIndex = primary.ToString(),
                ManagedRuntime = GateRuntime.Capture(),
                InsertBatch = batchSize, ConcurrentWriters = writers,
                SeedBatch = seedBatch, KeyPrefixes = keyPrefixes,
                TieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "runtime-default",
                CacheModes = caches.Select(value => value.ToString()).ToArray(),
                OnlyInterfaceDb = onlyInterfaceDb, QueriesOnly = queriesOnly, CompareOrdinalStrings = compareOrdinalStrings,
                ReadProbes = readProbes, RetainCacheObjects = retainCacheObjects,
                CompareSerializers = compareSerializers, ProtobufOnly = protobufOnly, IncludeSqlServerDapper = includeSqlDapper,
                SkipFile = skipFile, SegmentDurability = segmentDurability.ToString(),
                IncludeAtlas = includeAtlas, SkipSegment = skipSegment, MeasureSnapshot = measureSnapshot,
                AtlasDurability = includeAtlas ? segmentDurability.ToString() : null,
                QueryKinds = queryKinds.Select(kind => kind.ToString()).ToArray(),
                Reverse = reverse, MaterializationContract = GateRecordMaterialization.Contract,
                SqliteVersion = new SqliteConnection("Data Source=:memory:").ServerVersion,
                SqlServerVersion = sqlServerVersion, SqlServerDelayedDurability = sqlServerDurability, Assemblies = assemblies,
                SqlIndexProfile = "Id primary key; Age; Role+Age; Name; SQLite ordinal prefix GLOB. No SQL substring/suffix index.",
                Metrics = metrics, Storage = storage, QueryPlans = queryPlans,
                Failures = failures, Passed = failures.Count == 0
            }, new JsonSerializerOptions { WriteIndented = true }));
            // Only the unique directory created by this invocation is removed.
            Directory.Delete(root, recursive: true);
        }

        async Task MeasureStoreAsync(IProductionGateStore store)
        {
            var expected = source.ToDictionary(record => record.Id, StringComparer.Ordinal);
            await Measure("initialize-empty", 1, 0, _ => store.InitializeAsync());
            if (batchSize > 1 || writers > 1)
            {
                var width = Math.Max(writers, batchSize);
                var groups = source.Chunk(width).ToArray();
                var operation = batchSize > 1 ? $"batch-insert-{width}" : $"concurrent-insert-{width}";
                async ValueTask InsertGroup(GateRecord[] rows)
                {
                    if (batchSize > 1) await ((IBatchInsertGateStore)store).InsertBatchAsync(rows);
                    else await Task.WhenAll(rows.Select(row => Task.Run(async () => await store.InsertAsync(row))));
                }

                var prelude = Enumerable.Range(0, width * 3).Select(i => GateRecord.Create(i, "prelude")).ToArray();
                foreach (var group in prelude.Chunk(width)) await InsertGroup(group);
                foreach (var row in prelude) expected.Add(row.Id, row);
                await Measure(operation, groups.Length, width, i => InsertGroup(groups[i]));
                await ValidateAsync();
                await store.ReopenAsync();
                await ValidateAsync();
                var matches = expected.Values.Where(row => row.Age >= 75).ToArray();
                VerifyQuery(await store.QueryAsync(GateQueryKind.Range, source[0].Id),
                    new(matches.Length, matches.Sum(row => row.MaterializedChecksum)));
                return;
            }
            var warmup = GateRecord.Create(int.MaxValue, "warmup");
            await store.InsertAsync(warmup);
            if (!await store.DeleteAsync(warmup.Id)) throw new InvalidOperationException("Warmup delete failed.");
            if (seedBatch == 1)
                await Measure("seed-object-per-operation", records, 1, index => store.InsertAsync(source[index]));
            else
            {
                var chunks = source.Chunk(seedBatch).ToArray();
                await Measure($"seed-batch-{seedBatch}", chunks.Length, seedBatch,
                    index => ((IBatchInsertGateStore)store).InsertBatchAsync(chunks[index]));
            }
            await ValidateAsync();
            await Measure("provider-specific-startup", 1, records, _ => store.ReopenAsync());
            await ValidateAsync();

            var id = source[records / 2].Id;
            using var retained = retainCacheObjects && store is ICacheReadProbeGateStore cacheStore
                && store.CacheModeName != nameof(StorageObjectCacheMode.MetadataOnly)
                ? await cacheStore.RetainReadObjectsAsync(records) : null;
            // Exercise each selected shape before the first timed read. Repeated calls to a
            // single cheap query alone would leave the first broad query paying tiered JIT.
            var controls = queryKinds.Select(kind =>
            {
                var matches = source.Where(record => Matches(record, kind, id)).ToArray();
                return (Kind: kind, Expected: new GateQueryResult(matches.Length, matches.Sum(record => record.MaterializedChecksum)));
            }).ToArray();
            if (warmupMs > 0)
            {
                var clock = Stopwatch.StartNew();
                do
                {
                    foreach (var (kind, expectedQuery) in controls)
                        VerifyQuery(await store.QueryAsync(kind, id), expectedQuery);
                } while (clock.ElapsedMilliseconds < warmupMs);
            }
            if (readProbes)
            {
                var read = store is ICacheReadProbeGateStore pointStore
                    ? await pointStore.PreparePointReadProbeAsync(id)
                    : () => store.QueryAsync(GateQueryKind.Exact, id);
                var expectedRead = new GateQueryResult(1, source[records / 2].MaterializedChecksum);
                for (var i = 0; i < 16; i++) VerifyQuery(await read(), expectedRead);
                await Measure("read-known-key", Math.Max(1000, iterations), 1,
                    async _ => VerifyQuery(await read(), expectedRead));
            }
            if (store is IQueryPlanGateStore planner)
            {
                var plans = await planner.ExplainQueriesAsync(id);
                if (!plans["Range"].Any(line => line.Contains("IX_Records_Age", StringComparison.Ordinal))
                    || !plans["Prefix"].Any(line => line.Contains("IX_Records_Name", StringComparison.Ordinal)))
                    throw new InvalidOperationException("SQLite range/prefix control did not use its index.");
                queryPlans.Add(new { store.EngineName, Plans = plans });
            }
            foreach (var (kind, expectedQuery) in controls)
            {
                for (var i = 0; i < 5; i++) VerifyQuery(await store.QueryAsync(kind, id), expectedQuery);
                await Measure("query-" + kind.ToString().ToLowerInvariant(), iterations, expectedQuery.Count,
                    async _ => VerifyQuery(await store.QueryAsync(kind, id), expectedQuery));
            }
            if (readers > 1)
            {
                foreach (var (kind, expectedQuery) in controls)
                {
                    async ValueTask ReadGroupAsync(int _)
                    {
                        // Queue every reader, including providers with synchronous completions.
                        // Report the wall time of a complete group, including scheduling.
                        var tasks = new Task[readers];
                        for (var index = 0; index < tasks.Length; index++)
                            tasks[index] = Task.Run(async () => VerifyQuery(await store.QueryAsync(kind, id), expectedQuery));
                        await Task.WhenAll(tasks);
                    }
                    for (var i = 0; i < 3; i++) await ReadGroupAsync(i);
                    await Measure($"group-{readers}-" + kind.ToString().ToLowerInvariant(), iterations,
                        checked(readers * expectedQuery.Count), ReadGroupAsync);
                }
            }
            if (compareOrdinalStrings && store is IOrdinalStringGateStore ordinalStore)
            {
                queryPlans.Add(new { store.EngineName, StringPlans = ordinalStore.ExplainStringQueries() });
                foreach (var kind in new[] { GateQueryKind.Prefix, GateQueryKind.Suffix })
                {
                    var matches = source.Where(record => Matches(record, kind, id)).ToArray();
                    var expectedQuery = new GateQueryResult(matches.Length, matches.Sum(record => record.MaterializedChecksum));
                    for (var i = 0; i < 5; i++) VerifyQuery(await ordinalStore.QueryOrdinalAsync(kind), expectedQuery);
                    await Measure("query-ordinal-" + kind.ToString().ToLowerInvariant(), iterations, matches.Length,
                        async _ => VerifyQuery(await ordinalStore.QueryOrdinalAsync(kind), expectedQuery));
                }
            }
            if (measureSnapshot)
            {
                await ValidateAsync();
                await Measure("snapshot-verify-all", Math.Min(10, iterations), records, _ => new ValueTask(ValidateAsync()));
            }
            if (queriesOnly)
            {
                await store.ReopenAsync();
                await ValidateAsync();
                storage.Add(new { store.EngineName, store.CacheModeName, RemainingRecords = expected.Count, Stats = store.GetStorageStats() });
                return;
            }
            var probe = await ((IExistenceGateStore)store).PrepareExistenceProbeAsync(id);
            for (var i = 0; i < 16; i++) if (!await probe()) throw new InvalidOperationException("Missing existence probe.");
            await Measure("exists-known-key", 2000, 1, async _ =>
            {
                if (!await probe()) throw new InvalidOperationException("Existence result changed.");
            });

            var updates = Enumerable.Range(0, mutations).Select(i => source[(int)((long)i * records / mutations)]
                with { Age = 100, Content = $"updated content {i}", Revision = 1 }).ToArray();
            // First mutation warms the update path. Timed mutations cover distinct evenly spaced keys.
            var warmupUpdate = updates[0] with { Age = 99, Content = "update warmup", Revision = 0 };
            if (!await store.UpdateAsync(warmupUpdate)) throw new InvalidOperationException("Warmup update failed.");
            expected[updates[0].Id] = warmupUpdate;
            await Measure("update-indexed-fields", mutations, 1, async index =>
            {
                if (!await store.UpdateAsync(updates[index])) throw new InvalidOperationException("Update failed.");
            });
            foreach (var updated in updates) expected[updated.Id] = updated;
            await ValidateAsync();
            var rangeExpected = expected.Values.Where(record => Matches(record, GateQueryKind.Range, id)).ToArray();
            VerifyQuery(await store.QueryAsync(GateQueryKind.Range, id),
                new(rangeExpected.Length, rangeExpected.Sum(record => record.MaterializedChecksum)));
            // Verify updated fields from durable storage before deleting the changed rows.
            await store.ReopenAsync();
            await ValidateAsync();

            await Measure("delete-by-id", mutations, 1, async index =>
            {
                if (!await store.DeleteAsync(updates[index].Id)) throw new InvalidOperationException("Delete failed.");
            });
            foreach (var updated in updates) expected.Remove(updated.Id);
            if (expected.ContainsKey(id))
            {
                if (!await store.DeleteAsync(id)) throw new InvalidOperationException("Probe delete failed.");
                expected.Remove(id);
            }
            if (await probe()) throw new InvalidOperationException("Deleted key still exists.");
            await store.ReopenAsync();
            await ValidateAsync();
            storage.Add(new { store.EngineName, store.CacheModeName, RemainingRecords = expected.Count, Stats = store.GetStorageStats() });

            async Task ValidateAsync()
            {
                var actual = await store.SnapshotAsync();
                if (actual.Count != expected.Count || expected.Any(pair => !actual.TryGetValue(pair.Key, out var value) || value != pair.Value))
                    throw new InvalidOperationException("Full snapshot/count/field verification failed.");
            }
            async Task Measure(string operation, int count, int resultCount, Func<int, ValueTask> action)
            {
                var samples = new double[count];
                var allocated = GC.GetTotalAllocatedBytes(true);
                for (var i = 0; i < count; i++)
                {
                    var timestamp = Stopwatch.GetTimestamp();
                    await action(i);
                    samples[i] = Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
                }
                allocated = GC.GetTotalAllocatedBytes(true) - allocated;
                var sorted = samples.Order().ToArray();
                var metric = new Metric(store.EngineName, store.CacheModeName, operation, records,
                    resultCount, samples, (double)allocated / count,
                    sorted[(int)Math.Ceiling(count * .50) - 1], sorted[(int)Math.Ceiling(count * .95) - 1], samples.Average());
                metrics.Add(metric);
                Console.WriteLine($"  {operation}: p50 {metric.P50Ms:F4} ms; p95 {metric.P95Ms:F4} ms");
            }
        }
    }
    private static void VerifyQuery(GateQueryResult actual, GateQueryResult expected)
    {
        if (actual != expected) throw new InvalidOperationException($"Query returned {actual}; expected {expected}.");
    }
    private static bool Matches(GateRecord record, GateQueryKind kind, string id) => kind switch
    {
        GateQueryKind.Exact => record.Id == id,
        GateQueryKind.Range => record.Age >= 75,
        GateQueryKind.Prefix => record.Name.StartsWith("customer-00000", StringComparison.Ordinal),
        GateQueryKind.Suffix => record.Name.EndsWith("special-tail", StringComparison.Ordinal),
        GateQueryKind.Contains => record.Content.Contains("rare-needle", StringComparison.Ordinal),
        GateQueryKind.BroadConjunction => record.Role == "student" && record.Age >= 40,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
