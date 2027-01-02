// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Globalization;
using InterfaceDB.Contracts;
using InterfaceDB.Development.Samples.Designer;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Tools.Designer.Workspace;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Tools.Designer;

[TestClass]
public sealed class StudioReportScanTests
{
    private const string Alias = "products";

    private sealed class Config(string root, ContractRepositoryType provider, StorageObjectCacheMode cache)
        : IDbContractConfigDto<IProduct>
    {
        public string EnvelopeDICacheKey => Alias;
        public string ContractName => nameof(IProduct);
        public string FileExtension => ".mpk";
        public string DataRoot => root;
        public string ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => provider;
        public StoragePolicy StoragePolicy => StoragePolicy.Default with
        {
            HydrateOnInitialize = false, ObjectCacheMode = cache, WatchStorageChanges = false
        };
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
    }

    private static ServiceProvider Open(Config settings, int maximumRows = 10_000, ICacheGeneration? generation = null)
    {
        var services = new ServiceCollection();
        switch (settings.RepositoryType)
        {
            case ContractRepositoryType.FileSystem: services.AddFileRepository(settings); break;
            case ContractRepositoryType.SegmentCore: services.AddSegmentCoreRepository(settings); break;
            case ContractRepositoryType.AtlasCore: services.AddAtlasCoreRepository(settings); break;
            case ContractRepositoryType.Memory: services.AddMemoryRepository(settings); break;
            default: throw new ArgumentException("Unknown provider.");
        }
        var snapshots = generation ?? new CacheGeneration();
        services.AddInterfaceDbStudio(new() { RequiredRole = "designer" }).AddSharedStudioRepository<IProduct>(new(Alias)
        {
            Fields = ["Category", "UnitPrice"],
            Layers = new()
            {
                Dimensions = ["Category"], Measures = ["UnitPrice"], SnapshotId = _ => snapshots.Current,
                AllowReportCache = true, AllowRecordCache = true, MaximumRows = maximumRows, LifetimeSeconds = 300
            }
        }, Fixture.Issuer, _ => true);
        return services.BuildServiceProvider(validateScopes: true);
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.FileSystem, StorageObjectCacheMode.StrongObject)]
    [DataRow(ContractRepositoryType.FileSystem, StorageObjectCacheMode.WeakObject)]
    [DataRow(ContractRepositoryType.SegmentCore, StorageObjectCacheMode.StrongObject)]
    [DataRow(ContractRepositoryType.SegmentCore, StorageObjectCacheMode.WeakObject)]
    [DataRow(ContractRepositoryType.AtlasCore, StorageObjectCacheMode.StrongObject)]
    [DataRow(ContractRepositoryType.AtlasCore, StorageObjectCacheMode.WeakObject)]
    public async Task ColdReport_DoesNotPopulateOrEvictTheObjectCache(ContractRepositoryType store, StorageObjectCacheMode cache)
    {
        var folder = Path.Combine(SampleWorkspaceTests.Scratch, "scan-" + Guid.NewGuid().ToString("N"));
        try
        {
            var config = new Config(folder, store, cache);
            string first;
            await using (var seed = Open(config))
            {
                var repository = seed.GetRequiredKeyedService<IRepository<IProduct>>(Alias);
                var products = await repository.SaveManyAsync(Enumerable.Range(1, 25).Select(i =>
                    new Product { Category = i % 2 == 0 ? "Desk" : "Paper", Id = i, UnitPrice = i, Name = $"Item {i}" }));
                first = products.First().Envelope!.EnvelopeCacheKey;
            }
            await using var active = Open(config);
            await using var scope = active.CreateAsyncScope();
            var host = scope.ServiceProvider.GetRequiredService<IStudioLayerHost>();
            var user = Fixture.Identity("alice");
            var info = host.DescribeLayers(user).Single();
            Assert.AreEqual(RepositoryPlacement.Local, info.Mode);
            Assert.AreEqual(cache, info.ObjectCache);
            var envelopes = active.GetRequiredKeyedService<IEnvelopeRepository<IProduct>>(Alias);
            var objects = (ICachedEnvelopeSource<IProduct>)envelopes;
            var query = new GroupQuery("Category", GroupOperation.Sum, "UnitPrice");
            Assert.IsEmpty(objects.EnumerateCachedObjects());
            var cold = await host.ReadReportAsync(user, Alias, query, CacheRead.ReadThrough);
            Assert.AreEqual(StudioReadSource.Repository, cold.Source);
            Assert.AreEqual(25, cold.Result!.Records);
            Assert.AreEqual(325m, cold.Result.Total);
            Assert.IsEmpty(objects.EnumerateCachedObjects());
            var pinned = await envelopes.GetPhysicalAsync(first);
            Assert.IsNotNull(pinned);
            Assert.AreEqual(first, objects.EnumerateCachedObjects().Single().Key);
            pinned.ObjectInstance!.UnitPrice = -100;
            var rerun = await host.ReadReportAsync(user, Alias, query, CacheRead.Refresh);
            Assert.AreEqual(325m, rerun.Result!.Total);
            var single = objects.EnumerateCachedObjects().Single();
            Assert.AreEqual(first, single.Key);
            Assert.AreEqual(1m, single.Value.UnitPrice);
            Assert.AreEqual(StudioReadSource.Cache, (await host.ReadReportAsync(user, Alias, query, CacheRead.CacheOnly)).Source);
            GC.KeepAlive(pinned);
        }
        finally { DeleteOwnedFolder(new(folder)); }
    }

    [TestMethod]
    public async Task ASecondStudioUserCannotSeeTheMemoryStoreOrItsCachedPagesAndReports()
    {
        const string cart = "shopping-cart";
        var snapshot = Guid.NewGuid();
        var services = new ServiceCollection();
        services.AddMemoryRepository<IProduct>(Alias);
        services.AddMemoryRepository<ICartItem>(cart);
        services.AddInterfaceDbStudio(new() { RequiredRole = "designer" }).AddStudioRepository<ICartItem>(new(cart)
        {
            Fields = ["ProductId", "Name", "Quantity"],
            Layers = new()
            {
                Dimensions = ["Name"], Measures = ["Quantity"], SnapshotId = _ => snapshot,
                AllowRecordCache = true, AllowReportCache = true
            }
        }, (sp, _) => StudioRepository<ICartItem>.ForUser(sp.GetInterfaceDbRepository<ICartItem>(cart), new(Fixture.Issuer, "alice")));
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await provider.GetInterfaceDbRepository<ICartItem>(cart).SaveAsync(new CartItem { ProductId = 1, Name = "Paper", Quantity = 7 });
        await using var scope = provider.CreateAsyncScope();
        var host = scope.ServiceProvider.GetRequiredService<IStudioLayerHost>();
        var user = Fixture.Identity("alice");
        var other = Fixture.Identity("bob");
        var group = new GroupQuery("Name", GroupOperation.Sum, "Quantity");
        Assert.AreEqual(MemoryWriteMode.MemoryOnly, host.DescribeLayers(user).Single().MemoryWrites);
        await host.ReadRecordsAsync(user, cart, 0, CacheRead.ReadThrough);
        await host.ReadReportAsync(user, cart, group, CacheRead.ReadThrough);
        Assert.AreEqual(0, host.DescribeLayers(other).Length);
        foreach (var mode in Enum.GetValues<CacheRead>())
        {
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => host.ReadRecordsAsync(other, cart, 0, mode).AsTask());
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => host.ReadReportAsync(other, cart, group, mode).AsTask());
        }
        Assert.AreEqual(StudioReadSource.Cache, (await host.ReadRecordsAsync(user, cart, 0, CacheRead.CacheOnly)).Source);
        Assert.AreEqual(7m, (await host.ReadReportAsync(user, cart, group, CacheRead.CacheOnly)).Result!.Total);
    }

    [TestMethod]
    public async Task MemoryRefreshesPagesAndTotalsWhenOnlyTheRepositorySnapshotChanges()
    {
        var config = new Config("", ContractRepositoryType.Memory, StorageObjectCacheMode.MetadataOnly);
        await using var active = Open(config);
        await using var scope = active.CreateAsyncScope();
        var host = scope.ServiceProvider.GetRequiredService<IStudioLayerHost>();
        var repo = scope.ServiceProvider.GetRequiredKeyedService<IRepository<IProduct>>(Alias);
        var user = Fixture.Identity("alice");
        var query = new GroupQuery("Category", GroupOperation.Sum, "UnitPrice");
        var saved = await repo.SaveAsync(new Product { Id = 2, Name = "Paper", Category = "Art", UnitPrice = 25 });
        Assert.AreEqual(StudioReadSource.Repository, (await host.ReadRecordsAsync(user, Alias, 0, CacheRead.ReadThrough)).Source);
        Assert.AreEqual(25m, (await host.ReadReportAsync(user, Alias, query, CacheRead.ReadThrough)).Result!.Total);
        Assert.AreEqual(StudioReadSource.Cache, (await host.ReadRecordsAsync(user, Alias, 0, CacheRead.CacheOnly)).Source);
        saved.UnitPrice = 49;
        await repo.SaveAsync(saved);
        Assert.AreEqual(StudioReadSource.Miss, (await host.ReadRecordsAsync(user, Alias, 0, CacheRead.CacheOnly)).Source);
        Assert.AreEqual(StudioReadSource.Miss, (await host.ReadReportAsync(user, Alias, query, CacheRead.CacheOnly)).Source);
        Assert.AreEqual(49m, (await host.ReadReportAsync(user, Alias, query, CacheRead.ReadThrough)).Result!.Total);
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.FileSystem)]
    [DataRow(ContractRepositoryType.SegmentCore)]
    [DataRow(ContractRepositoryType.AtlasCore)]
    [DataRow(ContractRepositoryType.Memory)]
    public async Task VisiblePageAndReport_FollowConfirmedEditsAndDeletes(ContractRepositoryType store)
    {
        var folder = Path.Combine(SampleWorkspaceTests.Scratch, "changes-" + Guid.NewGuid().ToString("N"));
        try
        {
            ICacheGeneration snapshots = new CacheGeneration();
            var config = new Config(folder, store, StorageObjectCacheMode.StrongObject);
            await using var active = Open(config, generation: snapshots);
            await using var scope = active.CreateAsyncScope();
            var host = scope.ServiceProvider.GetRequiredService<IStudioLayerHost>();
            var repo = scope.ServiceProvider.GetRequiredKeyedService<IRepository<IProduct>>(Alias);
            var user = Fixture.Identity("alice");
            var query = new GroupQuery("Category", GroupOperation.Sum, "UnitPrice");
            async Task Verify(CacheRead mode, StudioReadSource source, string? name = null, decimal? price = null)
            {
                var read = await host.ReadRecordsAsync(user, Alias, 0, mode);
                var report = await host.ReadReportAsync(user, Alias, query, mode);
                Assert.AreEqual(source, read.Source);
                Assert.AreEqual(source, report.Source);
                if (source is StudioReadSource.Changed or StudioReadSource.Miss)
                {
                    Assert.IsNull(read.Page);
                    Assert.IsNull(report.Result);
                    return;
                }
                Assert.AreEqual(name is null ? 0 : 1, read.Page!.Rows.Length);
                Assert.AreEqual(read.Page.Rows.Length, report.Result!.Records);
                Assert.AreEqual(price, report.Result.Total);
                if (name is null) return;
                Assert.AreEqual(name, read.Page.Rows.Single().Cells.Single(c => c.Name == "Category").Value);
                Assert.AreEqual(new GroupRow(name, 1, price), report.Result.Rows.Single());
            }

            IProduct item;
            using (var insert = snapshots.BeginChange())
            {
                item = await repo.SaveAsync(new Product { Id = 1, Name = "Notebook", Category = "A", UnitPrice = 45m });
                insert.Complete();
            }
            await Verify(CacheRead.ReadThrough, StudioReadSource.Repository, "A", 45m);
            item.Category = "B";
            item.UnitPrice = 51m;
            await Verify(CacheRead.CacheOnly, StudioReadSource.Cache, "A", 45m);
            await Verify(CacheRead.Bypass, StudioReadSource.Repository, "A", 45m);
            using (var update = snapshots.BeginChange())
            {
                item = await repo.SaveAsync(item);
                await Verify(CacheRead.CacheOnly, StudioReadSource.Changed);
                update.Complete();
            }
            await Verify(CacheRead.CacheOnly, StudioReadSource.Miss);
            await Verify(CacheRead.ReadThrough, StudioReadSource.Repository, "B", 51m);
            await Verify(CacheRead.CacheOnly, StudioReadSource.Cache, "B", 51m);
            using (var delete = snapshots.BeginChange())
            {
                Assert.IsTrue(await repo.DeleteAsync(item));
                delete.Complete();
            }
            await Verify(CacheRead.CacheOnly, StudioReadSource.Miss);
            await Verify(CacheRead.ReadThrough, StudioReadSource.Repository);
            await Verify(CacheRead.CacheOnly, StudioReadSource.Cache);
        }
        finally { DeleteOwnedFolder(new(folder)); }
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.SegmentCore)]
    [DataRow(ContractRepositoryType.AtlasCore)]
    public async Task GroupedProducts_MatchIndependentTotalsAfterReopen(ContractRepositoryType store)
    {
        // Keep CI small. The opt-in workload uses the same applications, providers and validation as CI.
        var measured = int.TryParse(Environment.GetEnvironmentVariable("IDB_REPORT_ROWS"), out var count);
        if (!measured) count = 300;
        if (count is < 16 or > 1_000_000) throw new InvalidOperationException("Choose 16 to 1,000,000 records.");
        var config = new Config(Path.Combine(SampleWorkspaceTests.Scratch, "scale-" + Guid.NewGuid().ToString("N")),
            store, StorageObjectCacheMode.MetadataOnly);
        try
        {
            var totals = new decimal[16];
            var counts = new int[totals.Length];
            string Category(int index) => index.ToString("D2", CultureInfo.InvariantCulture);
            await using (var seed = Open(config, count))
            {
                var repo = seed.GetRequiredKeyedService<IRepository<IProduct>>(Alias);
                for (var start = 0; start < count; start += 1_000)
                {
                    var chunk = new Product[Math.Min(1_000, count - start)];
                    for (var index = 0; index < chunk.Length; ++index)
                    {
                        var i = start + index;
                        var group = i % totals.Length;
                        var amount = ((17 * i) % 10_001 - 500) / 100m;
                        totals[group] += amount;
                        counts[group]++;
                        chunk[index] = new Product { Id = i + 1, Category = Category(group), UnitPrice = amount, Name = $"Product {i}" };
                    }
                    Assert.AreEqual(chunk.Length, (await repo.SaveManyAsync(chunk)).Count);
                }
            }
            await using var active = Open(config, count);
            await using var scope = active.CreateAsyncScope();
            var host = scope.ServiceProvider.GetRequiredService<IStudioLayerHost>();
            var user = Fixture.Identity("alice", seconds: 3600);
            var query = new GroupQuery("Category", GroupOperation.Sum, "UnitPrice");
            var expected = totals.Select((amount, i) => new GroupRow(Category(i), counts[i], amount)).ToArray();
            async Task<double> Run(CacheRead mode)
            {
                var start = Stopwatch.GetTimestamp();
                var read = await host.ReadReportAsync(user, Alias, query, mode);
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Assert.AreEqual(mode == CacheRead.CacheOnly ? StudioReadSource.Cache : StudioReadSource.Repository, read.Source);
                Assert.AreEqual(count, read.Result!.Records);
                Assert.AreEqual(totals.Sum(), read.Result.Total);
                CollectionAssert.AreEqual(expected, read.Result.Rows);
                return elapsed;
            }
            await Run(CacheRead.ReadThrough);
            await Run(CacheRead.CacheOnly);
            if (measured)
            {
                Console.WriteLine("provider,records,sample,bypass_ms,hit_ms,allocated_scan_bytes");
                for (int i = 1; i <= 7; ++i)
                {
                    var before = GC.GetTotalAllocatedBytes(precise: true);
                    var elapsed = await Run(CacheRead.Bypass);
                    var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                    var hit = await Run(CacheRead.CacheOnly);
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"{store},{count},{i},{elapsed:F6},{hit:F6},{allocated}"));
                }
            }
            var objects = (ICachedEnvelopeSource<IProduct>)active.GetRequiredKeyedService<IEnvelopeRepository<IProduct>>(Alias);
            Assert.IsEmpty(objects.EnumerateCachedObjects());
        }
        finally { DeleteOwnedFolder(new(config.DataRoot)); }
    }

    private static void DeleteOwnedFolder(DirectoryInfo folder)
    {
        if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
        foreach (var item in folder.EnumerateFileSystemInfos())
        {
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (item is DirectoryInfo directory) DeleteOwnedFolder(directory);
            else item.Delete();
        }
        if (!folder.EnumerateFileSystemInfos().Any()) folder.Delete();
    }
}
