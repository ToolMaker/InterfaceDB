// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed class ScalarCacheTests
{
    [StorageScope(VersionTag = "1.0.0")]
    public interface IRow : IStoredContract<IRow>
    {
        [SearchIndex(SearchIndexMode.Exact)] string Name { get; set; }
    }

    public sealed class Row : IRow
    {
        public string Name { get; set; } = "";
        public IObjectEnvelope<IRow>? Envelope { get; private set; }
    }

    private sealed record Config(string DataRoot, StoragePolicy StoragePolicy) : IDbContractConfigDto<IRow>
    {
        public string EnvelopeDICacheKey => "scalar";
        public string ContractName => "scalar";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => ContractRepositoryType.None;
    }

    [TestMethod]
    [DataRow("Titan", false)]
    [DataRow("Orion", false)]
    [DataRow("Titan", true)]
    [DataRow("Orion", true)]
    public async Task ScalarCacheKeepsEditableCopiesIsolated(string engine, bool protobuf)
    {
        using var path = new ScratchDirectory();
        var config = new Config(path.Path, StoragePolicy.Default with
        {
            ObjectCacheMode = StorageObjectCacheMode.StrongObject, ScalarSnapshotBudgetBytes = 8192,
            UsePersistentSearchIndexCatalog = false, WatchStorageChanges = false
        });
        ServiceProvider Open()
        {
            var services = new ServiceCollection();
            if (protobuf)
            {
                // A stable search index alone never authorizes skipping a decode.
                var codec = new ProtobufSchema<IRow>().Map<Row>("row-v1", (1, nameof(Row.Name)))
                    .Build(supportsRetainedIndexValues: true);
                services.AddKeyedSingleton<IObjectSerializer<IRow>>(config.EnvelopeDICacheKey, codec);
            }
            if (engine == "Orion") services.AddOrderedTreeRepository(config);
            else services.AddTitanRepository(config);
            return services.BuildServiceProvider();
        }

        string key;
        long revision;
        string name = Guid.NewGuid().ToString("N");
        await using (var writer = Open())
        {
            var db = writer.GetRequiredService<IRepository<IRow>>();
            await db.InitializeAsync();
            var saved = await db.SaveAsync(new Row { Name = name });
            key = saved.Envelope!.EnvelopeCacheKey;
            saved.Name = "unsaved";
            var first = (await db.QueryFirstByStorageKeyAsync(key))!;
            var second = (await db.QueryFirstByStorageKeyAsync(key))!;
            Assert.AreEqual(name, first.Name);
            Assert.AreEqual(!protobuf, ReferenceEquals(first.Name, second.Name));
            Assert.AreNotSame(first, second);
            Assert.AreNotSame(first.Envelope, second.Envelope);
            first.Name = "edited";
            Assert.IsNull(await db.SearchFirstAsync(r => r.Name == "edited"));
            var updated = await db.SaveAsync(first);
            revision = updated.Envelope!.RevisionTimestampUtcMicroseconds;
            Assert.IsTrue(revision > second.Envelope!.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual(name, second.Name);
            Assert.AreEqual("edited", (await db.QueryFirstByStorageKeyAsync(key))!.Name);
        }
        await using var reader = Open();
        var repo = reader.GetRequiredService<IRepository<IRow>>();
        await repo.InitializeAsync();
        var a = (await repo.QueryFirstByStorageKeyAsync(key))!;
        var b = (await repo.QueryFirstByStorageKeyAsync(key))!;
        Assert.AreEqual("edited", a.Name);
        Assert.AreEqual(!protobuf, ReferenceEquals(a.Name, b.Name));
        Assert.AreEqual(revision, b.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.AreNotSame(a.Envelope, b.Envelope);
    }
}
