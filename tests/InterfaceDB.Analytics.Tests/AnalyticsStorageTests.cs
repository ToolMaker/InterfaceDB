// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.Serialization;
using InterfaceDB.Analytics;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Analytics;

[TestClass]
public sealed class AnalyticsStorageTests
{
    [StorageScope(VersionTag = "1.0.0")]
    public interface ISale : IStoredContract<ISale>
    {
        [Dimension, SearchIndex] string Country { get; set; }
        [Measure, SearchIndex] decimal Amount { get; set; }
    }

    public sealed class Sale : ISale
    {
        public string Country { get; set; } = "ZA";
        public decimal Amount { get; set; }
        [IgnoreDataMember] public IObjectEnvelope<ISale>? Envelope { get; private set; }
    }

    private const string Store = "sales";
    private const string Report = "by-country";

    private sealed record Config(string DataRoot, ContractRepositoryType RepositoryType) : IDbContractConfigDto<ISale>
    {
        public string EnvelopeDICacheKey => Store;
        public string ContractName => "sales";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? ActiveVersion => "1.0.0";
        public StoragePolicy StoragePolicy => StoragePolicy.Default with
        {
            RaiseNotifications = false, WatchStorageChanges = false, HydrateOnInitialize = false,
            ObjectCacheMode = StorageObjectCacheMode.MetadataOnly, UsePersistentSearchIndexCatalog = false
        };
    }

    private static ServiceProvider Open(Config config, bool resident)
    {
        var services = new ServiceCollection();
        switch (config.RepositoryType)
        {
            case ContractRepositoryType.SegmentCore:
                services.AddSegmentCoreRepository(config, runtimeTypeAllowlist: new(typeof(Sale)));
                break;
            case ContractRepositoryType.AtlasCore:
                services.AddAtlasCoreRepository(config, runtimeTypeAllowlist: new(typeof(Sale)));
                break;
            case ContractRepositoryType.Blocks:
                if (resident) services.AddResidentBlockRepository(config, runtimeTypeAllowlist: new(typeof(Sale)));
                else services.AddTitanRepository(config, runtimeTypeAllowlist: new(typeof(Sale)));
                break;
            case ContractRepositoryType.OrderedTree:
                if (resident) services.AddResidentOrderedTreeRepository(config, runtimeTypeAllowlist: new(typeof(Sale)));
                else services.AddOrderedTreeRepository(config, runtimeTypeAllowlist: new(typeof(Sale)));
                break;
            default:
                throw new NotSupportedException();
        }
        services.AddAnalytics<ISale>(Store, options => options.Maintain(Report,
            new AnalyticsQuery<ISale>().GroupBy(x => x.Country).Measure(x => x.Amount)));
        return services.BuildServiceProvider(validateScopes: true);
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.SegmentCore, false)]
    [DataRow(ContractRepositoryType.AtlasCore, false)]
    [DataRow(ContractRepositoryType.Blocks, false)]
    [DataRow(ContractRepositoryType.Blocks, true)]
    [DataRow(ContractRepositoryType.OrderedTree, false)]
    [DataRow(ContractRepositoryType.OrderedTree, true)]
    public async Task CommittedChangesSurviveReopenWithoutPublicNotifications(ContractRepositoryType kind, bool resident)
    {
        var parent = OperatingSystem.IsWindows() ? @"C:\Temp" : Path.GetTempPath();
        var root = Path.Combine(parent, "InterfaceDB-Analytics-Storage-" + Guid.NewGuid().ToString("N"));
        var config = new Config(root, kind);
        try
        {
            await using (var provider = Open(config, resident))
            {
                var store = provider.GetRequiredKeyedService<IRepository<ISale>>(Store);
                var reports = provider.GetRequiredKeyedService<IAnalyticsRepository<ISale>>(Store);
                await reports.InitializeAsync();
                Assert.AreEqual(0L, await reports.CountAsync());

                var sale = await store.SaveAsync(new Sale { Amount = 100m });
                var stale = (await store.SearchFirstAsync(x => x.Country == "ZA"))!;
                var first = await reports.ReadAsync(Report);
                Assert.AreEqual(100m, first.Total.Sum);
                Assert.AreEqual(1L, await reports.CountAsync());

                sale.Country = "AU";
                sale.Amount = 150m;
                await store.SaveManyAsync([sale, new Sale { Amount = 20m }]);
                var moved = await reports.ReadAsync(Report);
                Assert.AreEqual(2L, await reports.CountAsync());
                Assert.AreEqual(170m, moved.Total.Sum);
                Assert.AreEqual(150m, moved.Groups.Single(g => g.Dimensions[0] is "AU").Totals.Sum);
                Assert.AreEqual(20m, moved.Groups.Single(g => g.Dimensions[0] is "ZA").Totals.Sum);
                Assert.IsFalse(moved.Rebuilt);
                Assert.AreEqual(2, moved.RowsExamined);

                // A conflict in the last item must also roll back the earlier update.
                var staged = (await store.SearchFirstAsync(x => x.Country == "ZA"))!;
                staged.Amount = 888m;
                stale.Amount = 500m;
                await Assert.ThrowsAsync<WriteConflictException<ISale>>(() =>
                    store.SaveManyAsync([staged, stale]).AsTask());
                Assert.AreEqual(moved.Total, (await reports.ReadAsync(Report)).Total);
                var deleted = (await store.SearchFirstAsync(x => x.Country == "ZA"))!;
                Assert.AreEqual(20m, deleted.Amount);
                Assert.IsTrue(await store.DeleteAsync(deleted));
                var remaining = await reports.ReadAsync(Report);
                Assert.AreEqual(1L, remaining.Total.Count);
                Assert.AreEqual(150m, remaining.Total.Sum);
                Assert.AreEqual(1, remaining.RowsExamined);
                Assert.AreEqual(100m, first.Total.Sum);
            }

            await using var reopened = Open(config, resident);
            var fresh = reopened.GetRequiredKeyedService<IAnalyticsRepository<ISale>>(Store);
            Assert.AreEqual(1L, await fresh.CountAsync());
            var restored = await fresh.ReadAsync(Report);
            Assert.AreEqual(1L, restored.Total.Count);
            Assert.AreEqual(150m, restored.Total.Sum);
            Assert.AreEqual("AU", restored.Groups.Single().Dimensions.Single());
        }
        finally
        {
            var directory = new DirectoryInfo(root);
            if (directory.Exists && directory.Parent?.FullName == Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) &&
                directory.Name.StartsWith("InterfaceDB-Analytics-Storage-", StringComparison.Ordinal) &&
                directory.LinkTarget is null)
                directory.Delete(recursive: true);
        }
    }
}
