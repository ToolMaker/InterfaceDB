// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Development.Experiments.BlockStorage.Comparison;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Files.Segments;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed class StorageConcurrencyTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    // Hold an in-flight read after it selected and read the old committed bytes.
    // An independent read and writes must finish before the first reader resumes.
    [TestMethod]
    [DataRow(ContractRepositoryType.FileSystem)]
    [DataRow(ContractRepositoryType.Blocks)]
    [DataRow(ContractRepositoryType.OrderedTree)]
    public async Task LateReadCannotBlockOtherKeysOrRepublishOlderRevision(ContractRepositoryType engine)
    {
        using var root = new ScratchDirectory();
        var gate = new PausedRead();
        long revision;
        await using (var services = Open(root.Path, engine, gate))
        {
            var repository = services.GetRequiredService<IRepository<IComparisonItem>>();
            var envelopes = services.GetRequiredService<IEnvelopeRepository<IComparisonItem>>();
            await repository.InitializeAsync();
            var originals = await repository.SaveManyAsync(Enumerable.Range(1, 3).Select(ComparisonItem.Create).ToArray());
            var b = originals.Single(r => r.Score == 2);
            var c = originals.Single(r => r.Score == 3);
            var oldRevision = b.Envelope!.RevisionTimestampUtcMicroseconds;
            var key = b.Id;
            gate.Arm();
            var slow = Task.Run(async () => await repository.QueryFirstByStorageKeyAsync(key));
            await gate.Entered.WaitAsync(Timeout);
            var other = Task.Run(async () => await repository.QueryFirstByStorageKeyAsync(c.Id));
            b.Data = Enumerable.Repeat((byte)91, 20_000).ToArray();
            b.Name = "replacement";
            var write = Task.Run(async () => await repository.SaveAsync(b));
            try
            {
                await Task.WhenAll((Task)other, write).WaitAsync(Timeout);
                Assert.AreEqual(c.Id, other.Result?.Id);
                revision = write.Result.Envelope!.RevisionTimestampUtcMicroseconds;
                Assert.IsGreaterThan(oldRevision, revision);
                var current = await repository.QueryFirstByStorageKeyAsync(key);
                Assert.AreEqual(revision, current!.Envelope!.RevisionTimestampUtcMicroseconds);
                CollectionAssert.AreEqual(b.Data, current.Data);
            }
            finally
            {
                gate.Resume();
                await Task.WhenAll((Task)other, write, slow).WaitAsync(Timeout);
            }

            var delayed = await slow;
            Assert.AreEqual(oldRevision, delayed!.Envelope!.RevisionTimestampUtcMicroseconds);
            CollectionAssert.AreEqual(ComparisonItem.Create(2).Data, delayed.Data);
            Assert.IsTrue(envelopes.TryGet(key, out var group));
            Assert.AreEqual(revision, group.Single().RevisionTimestampUtcMicroseconds,
                "A late reader regressed committed cache metadata.");
            delayed.Name = "stale";
            await Assert.ThrowsAsync<WriteConflictException<IComparisonItem>>(() => repository.SaveAsync(delayed).AsTask());
            Assert.AreEqual("replacement", (await repository.QueryFirstByStorageKeyAsync(key))!.Name);
        }
        await using var reopened = Open(root.Path, engine, gate);
        var verify = reopened.GetRequiredService<IRepository<IComparisonItem>>();
        await verify.InitializeAsync();
        var result = await verify.QueryFirstByStorageKeyAsync("item-00000002");
        Assert.AreEqual(revision, result!.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.AreEqual("replacement", result.Name);
        Assert.AreEqual(20_000, result.Data.Length);
        Assert.IsTrue(result.Data.All(b => b == 91));
        Assert.AreEqual("Name-003", (await verify.QueryFirstByStorageKeyAsync("item-00000003"))!.Name);
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.FileSystem, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(ContractRepositoryType.FileSystem, StorageObjectCacheMode.StrongObject)]
    [DataRow(ContractRepositoryType.FileSystem, StorageObjectCacheMode.WeakObject)]
    [DataRow(ContractRepositoryType.Blocks, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(ContractRepositoryType.Blocks, StorageObjectCacheMode.StrongObject)]
    [DataRow(ContractRepositoryType.Blocks, StorageObjectCacheMode.WeakObject)]
    [DataRow(ContractRepositoryType.OrderedTree, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(ContractRepositoryType.OrderedTree, StorageObjectCacheMode.StrongObject)]
    [DataRow(ContractRepositoryType.OrderedTree, StorageObjectCacheMode.WeakObject)]
    public async Task SameRevisionAllowsExactlyOneWriterAcrossReopen(ContractRepositoryType engine, StorageObjectCacheMode mode)
    {
        using var root = new ScratchDirectory();
        var gate = new PausedRead();
        const string key = "item-00000002";
        IComparisonItem winner;
        await using (var services = Open(root.Path, engine, gate, mode: mode))
        {
            var repository = services.GetRequiredService<IRepository<IComparisonItem>>();
            await repository.InitializeAsync();
            var original = await repository.SaveAsync(ComparisonItem.Create(2));
            var left = (await repository.QueryFirstByStorageKeyAsync(key))!;
            var right = (await repository.QueryFirstByStorageKeyAsync(key))!;
            Assert.AreNotSame(left, right);
            Assert.AreEqual(left.Envelope!.RevisionTimestampUtcMicroseconds, right.Envelope!.RevisionTimestampUtcMicroseconds);
            left.Score = 31;
            right.Score = 42;
            left.Data = Enumerable.Repeat((byte)31, 20_000).ToArray();
            right.Data = Enumerable.Repeat((byte)42, 83).ToArray();
            Assert.AreEqual(2, (await repository.SearchFirstAsync(r => r.Score == 2))!.Score);

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<IComparisonItem?> AttemptAsync(IComparisonItem item)
            {
                await start.Task;
                try { return await repository.SaveAsync(item); }
                catch (WriteConflictException<IComparisonItem>) { return null; }
            }
            var attempts = Task.WhenAll(AttemptAsync(left), AttemptAsync(right));
            start.SetResult();
            var outcomes = await attempts.WaitAsync(Timeout);
            Assert.AreEqual(1, outcomes.Count(r => r is not null), "Exactly one competing edit must commit.");
            winner = outcomes.Single(r => r is not null)!;
            Assert.IsGreaterThan(original.Envelope!.RevisionTimestampUtcMicroseconds, winner.Envelope!.RevisionTimestampUtcMicroseconds);
            await VerifyAsync(repository);
        }

        await using var reopened = Open(root.Path, engine, gate, mode: mode);
        var verify = reopened.GetRequiredService<IRepository<IComparisonItem>>();
        await verify.InitializeAsync();
        await VerifyAsync(verify);

        async Task VerifyAsync(IRepository<IComparisonItem> repository)
        {
            var score = winner.Score;
            var losingScore = score == 42 ? 31 : 42;
            var saved = (await repository.QueryFirstByStorageKeyAsync(key))!;
            Assert.AreEqual(score, saved.Score);
            Assert.AreEqual(winner.Envelope!.RevisionTimestampUtcMicroseconds, saved.Envelope!.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual(score == 31 ? 20_000 : 83, saved.Data.Length);
            Assert.IsTrue(saved.Data.All(b => b == score));
            Assert.AreEqual(key, (await repository.SearchFirstAsync(r => r.Score == score))!.Id);
            Assert.IsNull(await repository.SearchFirstAsync(r => r.Score == 2));
            Assert.IsNull(await repository.SearchFirstAsync(r => r.Score == losingScore));
        }
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.Blocks, 1, 1)]
    [DataRow(ContractRepositoryType.OrderedTree, 1, 1)]
    [DataRow(ContractRepositoryType.Blocks, 16, 8)]
    [DataRow(ContractRepositoryType.OrderedTree, 16, 8)]
    public async Task RegisteredReadLimitRespectsBothPolicyAndStore(ContractRepositoryType engine, int policyLimit, int expected)
    {
        using var root = new ScratchDirectory();
        await using var services = Open(root.Path, engine, new PausedRead(), reads: policyLimit);
        var actual = engine == ContractRepositoryType.Blocks
            ? services.GetRequiredKeyedService<BlockStoreOptions>("block-comparison").MaximumParallelReads
            : services.GetRequiredKeyedService<OrderedTreeStoreOptions>("block-comparison").MaximumParallelReads;
        Assert.AreEqual(expected, actual);
    }

    private static ServiceProvider Open(string path, ContractRepositoryType engine, PausedRead gate,
        int reads = 4, StorageObjectCacheMode mode = StorageObjectCacheMode.MetadataOnly)
    {
        var policy = StoragePolicy.Default with
        {
            DurabilityMode = StorageDurabilityMode.Durable, ObjectCacheMode = mode, MaxReadConcurrency = reads,
            WatchStorageChanges = false, HydrateOnInitialize = false, UsePersistentSearchIndexCatalog = false
        };
        var settings = new ComparisonConfig(path, engine, policy);
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IFileRecordReader>(settings.EnvelopeDICacheKey, gate);
        services.AddKeyedSingleton<ISegmentWindowReader>(settings.EnvelopeDICacheKey, gate);
        switch (engine)
        {
            case ContractRepositoryType.FileSystem:
                services.AddFileRepository(settings, storagePolicy: policy, storageIdentityFactory: new ComparisonFileIdentity(path),
                    runtimeTypeAllowlist: new(typeof(ComparisonItem)));
                break;
            case ContractRepositoryType.Blocks:
                services.AddBlockRepository(settings, new() { BlockSize = 4096, CacheBytes = 0 },
                    policy, new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
                break;
            case ContractRepositoryType.OrderedTree:
                services.AddOrderedTreeRepository(settings, new() { LeafBytes = 4096, CacheBytes = 0 },
                    policy, new ComparisonIdentity(), runtimeTypeAllowlist: new(typeof(ComparisonItem)));
                break;
            default: throw new ArgumentOutOfRangeException(nameof(engine));
        }
        return services.BuildServiceProvider();
    }
}

internal sealed class PausedRead : ISegmentWindowReader, IFileRecordReader
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _armed;
    public Task Entered => _entered.Task;
    internal void Arm() => Volatile.Write(ref _armed, 1);
    internal void Resume() => _resume.TrySetResult();
    private bool Claim() => Interlocked.Exchange(ref _armed, 0) == 1;

    public int Read(SafeFileHandle handle, Span<byte> destination, long offset, CancellationToken token)
    {
        var count = SegmentWindowReader.Instance.Read(handle, destination, offset, token);
        if (Claim())
        {
            _entered.TrySetResult();
            _resume.Task.WaitAsync(TimeSpan.FromSeconds(30), token).GetAwaiter().GetResult();
        }
        return count;
    }

    public ValueTask<int> ReadAsync(SafeFileHandle handle, Memory<byte> destination, long offset, CancellationToken token)
        => ValueTask.FromResult(Read(handle, destination.Span, offset, token));

    public async ValueTask<Stream> OpenReadAsync(string path, CancellationToken token = default)
    {
        var source = await FileRecordStorage.Instance.OpenReadAsync(path, token);
        if (!Claim()) return source;
        // Move the real bytes out of the handle so the pause isolates publication
        // from platform-specific file replacement behavior.
        byte[] data;
        await using (source)
        {
            data = new byte[checked((int)source.Length)];
            await source.ReadExactlyAsync(data, token);
        }
        _entered.TrySetResult();
        await _resume.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
        return new MemoryStream(data, writable: false);
    }
}
