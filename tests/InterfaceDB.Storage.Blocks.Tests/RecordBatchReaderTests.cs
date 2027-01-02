// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using InterfaceDB.Development.Experiments.BlockStorage.Comparison;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed class RecordBatchReaderTests
{
    private sealed class StorageEvents : EventListener
    {
        internal readonly ConcurrentQueue<EventWrittenEventArgs> Events = new();

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "InterfaceDB-Storage-Phases") EnableEvents(source, EventLevel.Verbose);
        }

        protected override void OnEventWritten(EventWrittenEventArgs data) => Events.Enqueue(data);
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow("Memory")]
    [DataRow("File")]
    [DataRow("SegmentCore")]
    [DataRow("Atlas")]
    [DataRow("Titan")]
    [DataRow("OrderedTree")]
    public async Task ExactBatchPreservesPhysicalIdentityAndMissesAcrossProviders(string store)
    {
        using var root = new ScratchDirectory();
        var policy = StoragePolicy.Default with
        {
            WatchStorageChanges = false, UsePersistentSearchIndexCatalog = false,
            HydrateOnInitialize = false, DurabilityMode = store == "Memory"
                ? StorageDurabilityMode.Performance : StorageDurabilityMode.Durable,
            ObjectCacheMode = StorageObjectCacheMode.StrongObject, RepositoryNotifications = new()
        };
        var config = new ComparisonConfig(root.Path, ContractRepositoryType.None, policy);
        var services = new ServiceCollection();
        var identity = new ComparisonIdentity();
        switch (store)
        {
            case "Memory": services.AddMemoryRepository(config, storagePolicy: policy, storageIdentityFactory: identity); break;
            case "File": services.AddFileRepository(config, storagePolicy: policy, storageIdentityFactory: new ComparisonFileIdentity(root.Path)); break;
            case "SegmentCore": services.AddSegmentCoreRepository(config, new(), policy, identity); break;
            case "Atlas": services.AddAtlasCoreRepository(config, new(), policy, identity); break;
            case "Titan": services.AddTitanRepository(config, new(), policy, identity); break;
            case "OrderedTree": services.AddOrderedTreeRepository(config, new(), policy, identity); break;
            default: throw new InvalidOperationException();
        }
        await using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredKeyedService<IRepository<IComparisonItem>>(config.EnvelopeDICacheKey);
        var reader = provider.GetRequiredKeyedService<IRecordBatchReader<IComparisonItem>>(config.EnvelopeDICacheKey);
        Assert.AreSame<object>(repository, reader);
        Assert.AreSame(reader, provider.GetRequiredService<IRecordBatchReader<IComparisonItem>>());
        await repository.InitializeAsync();
        using var listener = new StorageEvents();
        var first = await repository.SaveAsync(ComparisonItem.Create(1));
        var second = await repository.SaveAsync(ComparisonItem.Create(2));
        var events = listener.Events.ToArray();
        Assert.IsTrue(events.All(e => e.EventName is "Barrier" or "GrowingWrite" or "ProposalScan"
            && e.Payload!.All(p => p is long and >= 0)), "Storage events contain only bounded numeric dimensions.");
        long log = store switch
        {
            "File" => 1, "SegmentCore" => 2, "Atlas" => 4, "Titan" => 6, "OrderedTree" => 7, _ => 0
        };
        if (log == 0) Assert.IsFalse(events.Any(e => e.EventName == "GrowingWrite"));
        else
        {
            Assert.IsTrue(events.Any(e => e.EventName == "GrowingWrite" && (long)e.Payload![0]! == log && (long)e.Payload[1]! > 0), store);
            Assert.IsTrue(events.Any(e => e.EventName == "Barrier" && (long)e.Payload![0]! == log), store);
        }
        var a = first.Envelope!.EnvelopeCacheKey;
        var b = second.Envelope!.EnvelopeCacheKey;
        var result = await reader.GetByRecordIdsAsync(["absent", b, a, b, "absent"]);
        Assert.AreEqual(5, result.Count);
        Assert.IsNull(result[0]);
        Assert.IsNull(result[4]);
        Assert.AreEqual(2, result[1]!.Score);
        Assert.AreEqual(1, result[2]!.Score);
        Assert.AreSame(result[1], result[3]);
        Assert.AreEqual(second.Envelope.RevisionTimestampUtcMicroseconds, result[1]!.Envelope!.RevisionTimestampUtcMicroseconds);
        result[1]!.Score = 42;
        Assert.AreEqual(2, (await reader.GetByRecordIdsAsync([b]))[0]!.Score);
        Assert.AreEqual(0, (await reader.GetByRecordIdsAsync([])).Count);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await reader.GetByRecordIdsAsync([a, " "]));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
            await reader.GetByRecordIdsAsync(Enumerable.Repeat(a, 1025).ToArray()));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await reader.GetByRecordIdsAsync([a], new CancellationToken(true)));
    }
}
