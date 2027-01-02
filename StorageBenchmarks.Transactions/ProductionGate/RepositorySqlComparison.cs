// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InterfaceDB.Development.Benchmarks.ObjectDatabases;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Embedded;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Benchmarks.Transactions.ProductionGate;

// Application-level comparison: full repository/index/envelope path, not raw engine calls.
internal static class RepositorySqlComparison
{
    internal sealed record Metric(string Engine, string Cache, string Operation, int Records,
        int ResultCount, double[] SamplesMs, double AllocatedBytesPerOperation,
        double P50Ms, double P95Ms, double MeanMs);

    private sealed record StoreCase(Func<IComparisonObserver?, IProductionGateStore> Create,
        ContractRepositoryType Provider = ContractRepositoryType.None);

    public static async Task RunAsync(string[] args)
    {
        ComparisonArguments.Validate(args);
        string? Arg(string name) => ProductionGateOptions.ParseString(args, name);
        int Number(string name, int fallback) =>
            int.TryParse(Arg(name) ?? fallback.ToString(), out var result) && result > 0
                ? result : throw new ArgumentException(name);
        var features = ComparisonFeatures.Parse(Arg("--features"));
        var primaryOnly = (Arg("--indexes") ?? "standard").ToLowerInvariant() switch
        {
            "primary" => true,
            "standard" => false,
            _ => throw new ArgumentException("--indexes must be primary or standard.")
        };
        var sql = args.Contains("--include-sqlserver");
        var bulkCopy = args.Contains("--sql-bulk-copy");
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
        var insertOnly = batchSize > 1 || writers > 1 || args.Contains("--insert-only");
        var seedBatch = Number("--seed-batch", 1);
        var keyPrefixes = Number("--key-prefixes", 1);
        if (keyPrefixes > 100 || seedBatch > 256 || (seedBatch > 1 && (insertOnly || records % seedBatch != 0)))
            throw new ArgumentException("Use at most 100 key prefixes. Seed batches must divide the record count, be at most 256 and run outside insert-only mode.");
        if (bulkCopy && (!sql || batchSize == 1))
            throw new ArgumentException("--sql-bulk-copy requires --include-sqlserver and --insert-batch greater than 1.");
        if (batchSize > 256 && sql && (!bulkCopy || args.Contains("--include-sqlserver-dapper")))
            throw new ArgumentException("Above 256 rows use --sql-bulk-copy without Dapper. Parameterized SQL inserts are limited to 256 rows.");
        if (batchSize > 4096 || writers > 32 || (batchSize > 1 && writers > 1) || records % Math.Max(writers, batchSize) != 0)
            throw new ArgumentException("Use one insert mode, with groups dividing the record count. Batch maximum 4096, writer maximum 32.");
        var mutations = Math.Min(records, Number("--mutation-limit", 1000));
        var caches = (Arg("--cache") ?? "MetadataOnly,StrongObject,WeakObject").Split(',')
            .Select(value => Enum.Parse<StorageObjectCacheMode>(value, true)).ToArray();
        if (caches.Any(mode => !Enum.IsDefined(mode)) || caches.Distinct().Count() != caches.Length)
            throw new ArgumentException("--cache must specify distinct, valid cache modes.");
        var output = Path.GetFullPath(Arg("--output") ?? "sql-comparison.json");
        var label = Arg("--label") ?? "current";
        var reverse = args.Contains("--reverse");
        var onlyInterfaceDb = args.Contains("--only-interfacedb");
        if (onlyInterfaceDb && args.Contains("--include-sqlserver"))
            throw new ArgumentException("--only-interfacedb cannot be combined with --include-sqlserver.");
        var objectEngines = new List<IObjectComparisonEngine>();
        if (args.Contains("--include-btdb")) objectEngines.Add(new BtdbEngine());
        if (args.Contains("--include-veloxdb")) objectEngines.Add(new VeloxEngine());
        if (objectEngines.Count != 0 && (onlyInterfaceDb || primaryOnly))
            throw new ArgumentException("Object database comparisons require --indexes=standard and exclude --only-interfacedb.");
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
        if (insertOnly && (queriesOnly || readProbes || compareOrdinalStrings || measureSnapshot || readers > 1
            || Arg("--query-kind") is not null || warmupMs > 0))
            throw new ArgumentException("Insert-only measurements cannot include read benchmarks or query warm-up.");
        if (primaryOnly && compareOrdinalStrings)
            throw new ArgumentException("--compare-ordinal-strings requires --indexes=standard.");
        if (features != ComparisonFeatures.None && skipSegment && skipFile && !includeAtlas)
            throw new ArgumentException("No InterfaceDB provider selected for --features.");
        if (skipFile && !string.Equals(Arg("--features"), "all", StringComparison.OrdinalIgnoreCase) && features.Watchers)
            throw new ArgumentException("File watchers require the File provider.");
        if (skipSegment && !includeAtlas && !string.Equals(Arg("--features"), "all", StringComparison.OrdinalIgnoreCase)
            && features.Maintenance)
            throw new ArgumentException("Background maintenance requires SegmentCore or Atlas.");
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
        var root = Path.Combine(OperatingSystem.IsWindows() ? @"C:\Temp" : Path.GetTempPath(),
            "InterfaceDbSqlComparison", Guid.NewGuid().ToString("N"));
        // Keep key length and all searchable fields constant while varying the first
        // three UTF-8 bytes. With one prefix, retain the original fixture byte for byte.
        var source = Enumerable.Range(0, records).Select(index => keyPrefixes == 1
            ? GateRecord.Create(index)
            : GateRecord.Create(index, FormattableString.Invariant($"p{index % keyPrefixes:D2}"))).ToArray();
        var metrics = new List<Metric>();
        var writeWindows = new List<object>();
        var storage = new List<object>();
        var queryPlans = new List<object>();
        var indexChecks = new List<object>();
        var failures = new List<string>();
        var started = DateTimeOffset.UtcNow;
        string? sqlServerVersion = null;
        string? sqlServerDurability = null;
        var configurations = new List<object>();
        var factories = new List<StoreCase>();
        foreach (var cache in caches)
        {
            if (!skipFile) Add(ContractRepositoryType.FileSystem, CreateFileStore);
            if (!skipSegment) Add(ContractRepositoryType.SegmentCore, CreateSegmentStore);
            if (includeAtlas) Add(ContractRepositoryType.AtlasCore, CreateAtlasStore);

            void Add(ContractRepositoryType type,
                Func<StorageObjectCacheMode, bool, IComparisonObserver?, IProductionGateStore> create)
            {
                if (!protobufOnly) factories.Add(new(observer => create(cache, false, observer), type));
                if (compareSerializers || protobufOnly) factories.Add(new(observer => create(cache, true, observer), type));
            }
        }

        InterfaceDbGateStore CreateFileStore(StorageObjectCacheMode cache, bool protobuf, IComparisonObserver? observer) =>
            new(Path.Combine(root, $"file-{cache}" + (protobuf ? "-protobuf" : "")),
                cache, StorageDurabilityMode.Durable, engineName: protobuf ? "InterfaceDB Protobuf" : "InterfaceDB",
                serializerFactory: protobuf ? GateSerializers.CreateProtobuf : null,
                features: features.For(ContractRepositoryType.FileSystem), observer: observer, primaryOnly: primaryOnly);

        InterfaceDbGateStore CreateAtlasStore(StorageObjectCacheMode cache, bool protobuf, IComparisonObserver? observer) =>
            new(Path.Combine(root, $"atlas-{cache}-{(protobuf ? "protobuf" : "messagepack")}"),
                cache, StorageDurabilityMode.Durable, register: (services, options) =>
                    services.AddAtlasCoreRepository<IProductionGateRecord>(options,
                        new AtlasCoreRepositoryOptions
                        {
                            HardwareProfile = StorageHardwareProfile.Custom,
                            EnableBackgroundMaintenance = features.Maintenance,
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
                repositoryType: ContractRepositoryType.AtlasCore, serializerFactory: protobuf ? GateSerializers.CreateProtobuf : null,
                features: features.For(ContractRepositoryType.AtlasCore), observer: observer, primaryOnly: primaryOnly);

        InterfaceDbGateStore CreateSegmentStore(StorageObjectCacheMode cache, bool protobuf, IComparisonObserver? observer) =>
            new(Path.Combine(root, $"segment-{cache}-{(protobuf ? "protobuf" : "messagepack")}"),
                cache, StorageDurabilityMode.Durable, register: (services, options) =>
                {
                    services.AddSegmentCoreRepository<IProductionGateRecord>(options,
                        new SegmentCoreRepositoryOptions
                        {
                            HardwareProfile = StorageHardwareProfile.Custom,
                            EnableBackgroundMaintenance = features.Maintenance,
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
                repositoryType: ContractRepositoryType.SegmentCore, serializerFactory: protobuf ? GateSerializers.CreateProtobuf : null,
                features: features.For(ContractRepositoryType.SegmentCore), observer: observer, primaryOnly: primaryOnly);
        if (!onlyInterfaceDb)
        {
            foreach (var engine in objectEngines)
                factories.Add(new(_ => new ObjectComparisonGateStore(Path.Combine(root, engine.Name), engine)));
            factories.Add(new(_ => new SqliteGateStore(Path.Combine(root, "direct.db"),
                StorageDurabilityMode.Durable, SqliteClientKind.MicrosoftDataSqlite,
                createSecondaryIndexes: !primaryOnly, indexedRangeAndPrefix: true)));
            factories.Add(new(_ => new SqliteGateStore(Path.Combine(root, "dapper.db"),
                StorageDurabilityMode.Durable, SqliteClientKind.Dapper,
                createSecondaryIndexes: !primaryOnly, indexedRangeAndPrefix: true)));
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
            if (batchSize <= 256)
                factories.Add(new(_ => new SqlServerGateStore(connectionString, dropOnDispose: true, indexAge: true,
                    createSecondaryIndexes: !primaryOnly)));
            if (includeSqlDapper)
                factories.Add(new(_ => new SqlServerGateStore(connectionString, dropOnDispose: true, indexAge: true,
                    useDapper: true, createSecondaryIndexes: !primaryOnly)));
            if (bulkCopy)
                factories.Add(new(_ => new SqlServerGateStore(connectionString, dropOnDispose: true, indexAge: true,
                    createSecondaryIndexes: !primaryOnly, bulkCopy: true)));
        }
        if (reverse) factories.Reverse();
        Directory.CreateDirectory(root);
        try
        {
            foreach (var factory in factories)
            {
                string engine = factory.Provider.ToString(), cache = "";
                try
                {
                    // Observer lifetime includes every reopen. Dispose the store first, then
                    // flush the telemetry queue and verify the callbacks outside the timers.
                    var effective = features.For(factory.Provider);
                    var observer = factory.Provider == ContractRepositoryType.None || effective == ComparisonFeatures.None
                        ? null : new ComparisonObserver(effective);
                    await using (observer)
                    await using (var store = factory.Create(observer))
                    {
                        engine = store.EngineName;
                        cache = store.CacheModeName;
                        Console.WriteLine($"{label}: {engine}/{cache}, {records} records");
                        await MeasureStoreAsync(store, observer);
                    }
                    if (factory.Provider != ContractRepositoryType.None)
                    {
                        if (observer is null)
                            configurations.Add(new { Engine = engine, Cache = cache, Effective = effective });
                        else
                            configurations.Add(observer.Verify(engine, cache, ExpectedNotifications()));
                    }
                }
                catch (Exception exception)
                {
                    failures.Add($"{engine}/{cache}: {exception.GetType().Name}: {exception.Message}");
                    Console.Error.WriteLine(failures[^1]);
                    throw;
                }
            }
        }
        finally
        {
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            var assemblies = new[] { typeof(RepositorySqlComparison).Assembly, typeof(AtlasCoreOptions).Assembly,
                typeof(InterfaceDB.Repositories.IRepository<>).Assembly,
                typeof(InterfaceDB.Engine.Indexes.IPropertyIndexFactory).Assembly,
                typeof(InterfaceDB.Engine.Indexes.ManagedPropertyIndexFactory).Assembly,
                typeof(InterfaceDB.Engine.Storage.Records.IRecordReader).Assembly,
                typeof(InterfaceDB.Engine.Storage.Files.FileRecordStorage).Assembly,
                typeof(InterfaceDB.Engine.Storage.Memory.ResidentStoreFactory).Assembly,
                typeof(SegmentCoreOptions).Assembly, typeof(SqliteConnection).Assembly,
                typeof(Dapper.SqlMapper).Assembly, typeof(SqlConnection).Assembly }
                .Concat(GateSerializers.RuntimeDependencies())
                .Concat(objectEngines.SelectMany(engine => engine.Assemblies.Append(engine.GetType().Assembly)))
                .Distinct()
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
                InsertOnly = insertOnly, InsertBatch = batchSize, ConcurrentWriters = writers,
                SeedBatch = seedBatch, KeyPrefixes = keyPrefixes,
                TieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "runtime-default",
                CacheModes = caches.Select(value => value.ToString()).ToArray(),
                OnlyInterfaceDb = onlyInterfaceDb, QueriesOnly = queriesOnly, CompareOrdinalStrings = compareOrdinalStrings,
                ReadProbes = readProbes, RetainCacheObjects = retainCacheObjects,
                CompareSerializers = compareSerializers, ProtobufOnly = protobufOnly, IncludeSqlServerDapper = includeSqlDapper,
                SkipFile = skipFile, SegmentDurability = segmentDurability.ToString(),
                EmbeddedObjectDatabases = objectEngines.Select(e => new { e.Name, e.Storage, e.Durability }),
                IncludeAtlas = includeAtlas, SkipSegment = skipSegment, MeasureSnapshot = measureSnapshot,
                AtlasDurability = includeAtlas ? segmentDurability.ToString() : null,
                QueryKinds = queryKinds.Select(kind => kind.ToString()).ToArray(),
                Reverse = reverse, MaterializationContract = GateRecordMaterialization.Contract,
                SqliteVersion = new SqliteConnection("Data Source=:memory:").ServerVersion,
                SqlServerVersion = sqlServerVersion, SqlServerDelayedDurability = sqlServerDurability, Assemblies = assemblies,
                IndexMode = primaryOnly ? "primary" : "standard",
                InterfaceDbIndexStorage = primaryOnly ? "No secondary indexes" : "Memory only, rebuilt on open",
                SqlIndexProfile = primaryOnly ? "Id primary key only. SQLite ordinal prefix GLOB."
                    : "Id primary key and individual Age, Role, Name, Content and Revision indexes. SQLite ordinal prefix GLOB. No specialized SQL substring or suffix index.",
                SqlBulkCopy = bulkCopy,
                RequestedFeatures = features, InterfaceDbConfigurations = configurations,
                AccessPath = "Local repositories. No TCP, JWT or remote data policy.",
                InterfaceDbIndexProfile = primaryOnly ? "Physical ID lookup and scans. No secondary indexes."
                    : "Exact ID, age, role, name and revision. Age and revision ranges, name prefix and suffix, content substring.",
                Metrics = metrics, WriteWindows = writeWindows, Storage = storage, QueryPlans = queryPlans,
                IndexChecks = indexChecks,
                Failures = failures, Passed = failures.Count == 0
            }, new JsonSerializerOptions { WriteIndented = true }));
            // Only the unique directory created by this invocation is removed.
            Directory.Delete(root, recursive: true);
        }

        // Derive the expected event stream from the fixture, never from the callbacks.
        ExpectedEvents ExpectedNotifications()
        {
            if (insertOnly)
            {
                var warmups = Enumerable.Range(0, Math.Max(batchSize, writers) * 3)
                    .Select(i => GateRecord.Create(i, "prelude"));
                return new(EventDigest.From(source.Concat(warmups)), default, default);
            }
            var warmup = GateRecord.Create(int.MaxValue, "warmup");
            var created = EventDigest.From(source.Append(warmup));
            if (queriesOnly) return new(created, default, EventDigest.From([warmup]));
            var changes = Updates();
            var probe = source[records / 2];
            var deleted = changes.Append(warmup);
            if (!changes.Any(row => row.Id == probe.Id)) deleted = deleted.Append(probe);
            return new(created, EventDigest.From(changes.Prepend(WarmupUpdate(changes[0]))), EventDigest.From(deleted));
        }

        GateRecord[] Updates() => Enumerable.Range(0, mutations).Select(i => source[(int)((long)i * records / mutations)]
            with { Age = 100, Content = $"updated content {i}", Revision = 1 }).ToArray();
        static GateRecord WarmupUpdate(GateRecord row) => row with { Age = 99, Content = "update warmup", Revision = 0 };

        async Task MeasureStoreAsync(IProductionGateStore store, IComparisonObserver? observer)
        {
            var id = source[records / 2].Id;
            var expected = source.ToDictionary(record => record.Id, StringComparer.Ordinal);
            await Measure("initialize-empty", 1, 0, _ => store.InitializeAsync());
            if (insertOnly)
            {
                var width = Math.Max(writers, batchSize);
                var groups = source.Chunk(width).ToArray();
                var operation = batchSize > 1 ? $"batch-insert-{width}"
                    : writers > 1 ? $"concurrent-insert-{width}" : "single-insert";
                async ValueTask InsertGroup(GateRecord[] rows)
                {
                    if (batchSize > 1) await ((IBatchInsertGateStore)store).InsertBatchAsync(rows);
                    else if (writers > 1)
                        await Task.WhenAll(rows.Select(row => Task.Run(async () => await store.InsertAsync(row))));
                    else await store.InsertAsync(rows[0]);
                }

                var prelude = Enumerable.Range(0, width * 3).Select(i => GateRecord.Create(i, "prelude")).ToArray();
                foreach (var group in prelude.Chunk(width)) await InsertGroup(group);
                foreach (var row in prelude) expected.Add(row.Id, row);
                await MeasureWrites(operation, groups.Length, width, i => InsertGroup(groups[i]));
                await CheckIndexesAsync();
                await ValidateAsync();
                await store.ReopenAsync();
                await ValidateAsync();
                var matches = expected.Values.Where(row => row.Age >= 75).ToArray();
                VerifyQuery(await store.QueryAsync(GateQueryKind.Range, source[0].Id),
                    new(matches.Length, matches.Sum(row => row.MaterializedChecksum)));
                storage.Add(new { store.EngineName, store.CacheModeName, RemainingRecords = expected.Count, Stats = store.GetStorageStats() });
                return;
            }
            var warmup = GateRecord.Create(int.MaxValue, "warmup");
            await store.InsertAsync(warmup);
            if (!await store.DeleteAsync(warmup.Id)) throw new InvalidOperationException("Warmup delete failed.");
            if (seedBatch == 1)
                await MeasureWrites("seed-object-per-operation", records, 1, index => store.InsertAsync(source[index]));
            else
            {
                var chunks = source.Chunk(seedBatch).ToArray();
                await MeasureWrites($"seed-batch-{seedBatch}", chunks.Length, seedBatch,
                    index => ((IBatchInsertGateStore)store).InsertBatchAsync(chunks[index]));
            }
            await ValidateAsync();
            await Measure("provider-specific-startup", 1, records, _ => store.ReopenAsync());
            await ValidateAsync();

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
            await CheckIndexesAsync();
            async Task CheckIndexesAsync()
            {
                if (store is IComparisonIndexProbe check)
                {
                    var (enabled, evidence) = await check.ProbeIndexesAsync();
                    if (enabled == primaryOnly)
                        throw new InvalidDataException($"Unexpected secondary index setting for {store.EngineName}. {evidence}");
                    indexChecks.Add(new { store.EngineName, store.CacheModeName, SecondaryIndexes = enabled, Evidence = evidence });
                }
                if (store is not IQueryPlanGateStore planner) return;
                var plans = await planner.ExplainQueriesAsync(id);
                if (primaryOnly)
                {
                    if (!plans["Exact"].Any(line => line.Contains("SEARCH", StringComparison.Ordinal))
                        || plans.Values.SelectMany(lines => lines).Any(line => line.Contains("IX_Records_", StringComparison.Ordinal)))
                        throw new InvalidOperationException("SQLite primary-only query plan mismatch.");
                }
                else if (!plans["Range"].Any(line => line.Contains("IX_Records_Age", StringComparison.Ordinal))
                    || !plans["Prefix"].Any(line => line.Contains("IX_Records_Name", StringComparison.Ordinal)))
                    throw new InvalidOperationException("SQLite range/prefix control did not use its index.");
                queryPlans.Add(new { store.EngineName, Plans = plans });
                if (store is not IComparisonIndexProbe)
                    indexChecks.Add(new { store.EngineName, store.CacheModeName, SecondaryIndexes = !primaryOnly,
                        Evidence = "SQLite EXPLAIN QUERY PLAN verified." });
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

            var updates = Updates();
            // First mutation warms the update path. Timed mutations cover distinct evenly spaced keys.
            var warmupUpdate = WarmupUpdate(updates[0]);
            if (!await store.UpdateAsync(warmupUpdate)) throw new InvalidOperationException("Warmup update failed.");
            expected[updates[0].Id] = warmupUpdate;
            await MeasureWrites("update-indexed-fields", mutations, 1, async index =>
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

            await MeasureWrites("delete-by-id", mutations, 1, async index =>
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
            Task MeasureWrites(string operation, int count, int resultCount, Func<int, ValueTask> action)
                => Measure(operation, count, resultCount, action, write: true);

            async Task Measure(string operation, int count, int resultCount, Func<int, ValueTask> action, bool write = false)
            {
                // Exclude prelude callbacks. Never wait between individual commits. Report both
                // the writer window and the time through delivery of the last local callback.
                var waitForDelivery = write && features.Notifications && observer is not null;
                if (waitForDelivery) await observer!.DrainAsync();
                var samples = new double[count];
                var allocated = GC.GetTotalAllocatedBytes(true);
                var windowStart = Stopwatch.GetTimestamp();
                for (var i = 0; i < count; i++)
                {
                    var timestamp = Stopwatch.GetTimestamp();
                    await action(i);
                    samples[i] = Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
                }
                var writerMs = Stopwatch.GetElapsedTime(windowStart).TotalMilliseconds;
                double? throughDeliveryMs = null;
                if (waitForDelivery)
                {
                    await observer!.DrainAsync();
                    throughDeliveryMs = Stopwatch.GetElapsedTime(windowStart).TotalMilliseconds;
                }
                allocated = GC.GetTotalAllocatedBytes(true) - allocated;
                if (write)
                    writeWindows.Add(new
                    {
                        Engine = store.EngineName, Cache = store.CacheModeName, Operation = operation,
                        Rows = checked(count * resultCount), WriterMs = writerMs, ThroughSubscriberDeliveryMs = throughDeliveryMs
                    });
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
