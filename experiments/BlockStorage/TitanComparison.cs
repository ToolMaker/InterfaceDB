using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Experiments.BlockStorage.Comparison;

internal static partial class ConcurrencyChecks
{
    private sealed record TitanPhase(int Position, Sample Work, long Commits, long BytesAppended,
        long PageReads, long CacheHits, long SharedFlushes, long Pauses, long Deferred, double PausedMs);

    // No work on the timed read/write paths. Take counter snapshots at both boundaries.
    private sealed class MeasuredFactory(IStorageSessionFactory<BlockStoreOptions, IBlockStore> inner)
        : IStorageSessionFactory<BlockStoreOptions, IBlockStore>
    {
        internal IBlockStore Session { get; private set; } = null!;
        internal BlockStoreOptions Settings { get; private set; } = null!;
        public async ValueTask<IBlockStore> OpenAsync(string directory, BlockStoreOptions options,
            CancellationToken cancellationToken = default)
        {
            Settings = options;
            return Session = await inner.OpenAsync(directory, options, cancellationToken);
        }
    }

    internal static async Task RunTitanPair(string output, string size, int kib, string setup)
    {
        if (setup is not ("full-first" or "community-first" or "control"))
            throw new ArgumentException("Use full-first, community-first or control.", nameof(setup));
        bool control = setup == "control";
        if (kib is not (4 or 8 or 16)) throw new ArgumentOutOfRangeException(nameof(kib));
        var (records, rounds, saves, points) = size switch
        {
            "smoke" => (600, 2, 16, 8_192),
            "tune" => (512, 4, 128, 262_144),
            "verify" => (512, 10, 256, 524_288),
            "scale" => (10_000, 6, 256, 524_288),
            _ => throw new ArgumentException("Use smoke, tune, verify or scale.")
        };
        var path = Path.GetFullPath(output);
        if (File.Exists(path)) throw new IOException("Use an unused report path.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const int hotCount = 16;
        (int readers, int writers)[] shapes = [(1, 0), (8, 0), (0, 1), (0, 4), (8, 1), (8, 4)];
        int changes = (rounds + 1) * shapes.Count(shape => shape.writers != 0) * saves;
        var keys = Enumerable.Range(0, records).Select(i => $"item-{i:D8}").ToArray();
        var phases = new List<TitanPhase>();
        var started = DateTimeOffset.UtcNow;
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        using var root = new ScratchStoreDirectory(typed: true);
        var policy = StoragePolicy.Default with
        {
            DurabilityMode = StorageDurabilityMode.Durable, ObjectCacheMode = StorageObjectCacheMode.MetadataOnly,
            MaxReadConcurrency = 8, MaxConcurrency = 8, WatchStorageChanges = false,
            HydrateOnInitialize = false, UsePersistentSearchIndexCatalog = false, MaximumStoredObjectBytes = 4 * 1024 * 1024
        };
        var settings = new BlockStoreOptions { BlockSize = kib * 1024 };
        var full = new TitanFixture("Full", TitanEdition.Full, root.FullName, policy, settings, records, hotCount, changes);
        var other = new TitanFixture(control ? "SecondFull" : "Community", control ? TitanEdition.Full : TitanEdition.Community,
            root.FullName, policy, settings, records, hotCount, changes);
        var (first, second) = setup == "community-first" ? (other, full) : (full, other);
        await using (var a = await first.Start(keys))
        await using (var b = await second.Start(keys))
        {
            // Alternate the first edition for every shape across successive rounds.
            // Both stores see identical operations in the same order, including warm-up.
            for (int round = -1; round < rounds; round++)
            {
                for (int j = 0; j < shapes.Length; j++)
                {
                    int i = (j + round + shapes.Length) % shapes.Length;
                    var (readers, writers) = shapes[i];
                    for (int position = 0; position < 2; position++)
                    {
                        var fixture = ((round + i + position) & 1) == 0 ? full : other;
                        var before = fixture.Factory.Session.Statistics;
                        var work = await Measure(fixture.Endpoint, keys, fixture.Hot, fixture.Generations,
                            fixture.Revisions, fixture.Name, readers, writers, round, saves,
                            fixture.History, stop.Token, points);
                        var after = fixture.Factory.Session.Statistics;
                        long commits = after.Commits - before.Commits;
                        if (after.Records != records || (writers == 0 && work.Reads != points)
                            || commits > work.Saves || (writers > 0 && commits < 1)
                            || (fixture.Factory.Settings.MaximumPutsPerFlush == 1 && commits != work.Saves))
                            throw new InvalidDataException("Unexpected record, read or commit count.");
                        if (round >= 0)
                            phases.Add(new(position, work, commits, after.FileBytes - before.FileBytes,
                                after.PageReads - before.PageReads, after.CacheHits - before.CacheHits,
                                after.SharedFlushes - before.SharedFlushes,
                                after.Admission.Pauses - before.Admission.Pauses, after.Admission.Deferred - before.Admission.Deferred,
                                (after.Admission.Paused - before.Admission.Paused).TotalMilliseconds));
                    }
                }
                Console.WriteLine($"Titan {kib} KiB · {(round < 0 ? "warm-up" : $"pair {round + 1}/{rounds}")} complete");
            }
        }
        await full.ReopenAndVerify(keys, changes);
        await other.ReopenAndVerify(keys, changes);
        var result = new
        {
            Started = started, Completed = DateTimeOffset.UtcNow, RuntimeInformation.OSDescription,
            RuntimeInformation.FrameworkDescription, Environment.ProcessorCount, Size = size,
            Records = records, HotKeys = hotCount, Rounds = rounds, SavesPerWritePhase = saves, PointsPerReadPhase = points,
            Durability = "Durable", ObjectCache = "MetadataOnly", ReadSampleStride = 31,
            Setup = setup, Full = full.Factory.Settings, Community = control ? null : other.Factory.Settings,
            SecondFull = control ? other.Factory.Settings : null, Phases = phases,
            VerifiedOnReopenPerStore = records, VerifiedUpdatesPerStore = changes
        };
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(file, result, new JsonSerializerOptions
        {
            WriteIndented = true, Converters = { new JsonStringEnumConverter() }
        });
        Console.WriteLine($"Both stores verified after reopening · {records} records and {changes} updates each");
    }

    private sealed class TitanFixture(string name, TitanEdition edition, string root, StoragePolicy policy,
        BlockStoreOptions settings, int records, int hotCount, int changes)
    {
        internal string Name => name;
        internal MeasuredFactory Factory { get; } = new(new BlockStoreFactory());
        internal IRepository<IComparisonItem> Endpoint { get; private set; } = null!;
        internal IComparisonItem[] Hot { get; } = new IComparisonItem[hotCount];
        internal int[] Generations { get; } = new int[records];
        internal long[] Revisions { get; } = new long[records];
        internal RevisionHistory History { get; } = new(changes, hotCount);

        private ServiceProvider OpenStore()
        {
            var services = new ServiceCollection();
            var config = new ComparisonConfig(Path.Combine(root, name), ContractRepositoryType.Blocks, policy);
            services.AddKeyedSingleton<IStorageSessionFactory<BlockStoreOptions, IBlockStore>>(config.EnvelopeDICacheKey, Factory);
            services.AddTitanRepository(config, edition, settings, policy, new ComparisonIdentity(),
                runtimeTypeAllowlist: new(typeof(ComparisonItem)));
            return services.BuildServiceProvider();
        }

        internal async Task<ServiceProvider> Start(string[] keys)
        {
            await using (var seed = OpenStore())
            {
                var db = seed.GetRequiredService<IRepository<IComparisonItem>>();
                await db.InitializeAsync();
                foreach (var group in Enumerable.Range(0, records).Chunk(128))
                    await db.SaveManyAsync(group.Select(i => SetValue(ComparisonItem.Create(i), 0)).ToArray());
            }
            var sp = OpenStore();
            try
            {
                Endpoint = sp.GetRequiredService<IRepository<IComparisonItem>>();
                await Endpoint.InitializeAsync();
                for (int i = 0; i < keys.Length; i++)
                {
                    var item = await Endpoint.QueryFirstByStorageKeyAsync(keys[i]) ?? throw new InvalidDataException();
                    Revisions[i] = Validate(item, i, keys[i], 0);
                    if (i >= hotCount) continue;
                    Hot[i] = item;
                    History.Check(i, 0, Revisions[i]);
                }
                return sp;
            }
            catch
            {
                await sp.DisposeAsync();
                throw;
            }
        }

        internal async Task ReopenAndVerify(string[] keys, int expectedUpdates)
        {
            await using var sp = OpenStore();
            var db = sp.GetRequiredService<IRepository<IComparisonItem>>();
            await db.InitializeAsync();
            var seen = new HashSet<int>();
            await foreach (var item in db.QueryManyAsync(_ => true))
            {
                int i = item.Score;
                if (i < 0 || i >= records || !seen.Add(i)
                    || Validate(item, i, keys[i], Generations[i]) != Revisions[i])
                    throw new InvalidDataException($"Reopen mismatch on {name}.");
            }
            if (seen.Count != records || Generations.Sum() != expectedUpdates)
                throw new InvalidDataException("Missing records or updates after reopen.");
        }
    }
}
