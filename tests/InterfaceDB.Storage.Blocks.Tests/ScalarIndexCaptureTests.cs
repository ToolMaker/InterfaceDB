// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics.CodeAnalysis;
using System.Runtime.Serialization;
using InterfaceDB.Contracts;
using InterfaceDB.Development.Experiments.BlockStorage.Comparison;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

public sealed partial class BlockRepositoryTests
{
    private sealed class RecordingWriter<T>(Type implementation) : IRevisionObjectSerializer<T>,
        IScalarEnvelopeWriterFactory<T>, IScalarEnvelopeWriter<T> where T : class, IStoredContract<T>
    {
        private readonly BinaryObjectSerializer<T> _inner = new(runtimeTypeAllowlist: new(implementation));
        private IScalarEnvelopeWriter<T>? _writer;
        internal int Captures, Ordinary, Decodes;
        internal bool RejectLayout, ReturnWrongLength;
        public IScalarEnvelopeWriter<T>? BindScalarWriter(IReadOnlyList<string> properties)
        {
            _writer = ((IScalarEnvelopeWriterFactory<T>)_inner).BindScalarWriter(properties);
            return _writer is null ? null : this;
        }
        public bool TrySerialize(IObjectEnvelope<T> envelope, [NotNullWhen(true)] out byte[]? payload,
            [NotNullWhen(true)] out object?[]? values)
        {
            if (RejectLayout) { payload = null; values = null; return false; }
            if (!_writer!.TrySerialize(envelope, out payload, out values)) return false;
            Captures++;
            // Wire compatibility is essential even on stores reopened without this policy.
            CollectionAssert.AreEqual(_inner.Serialize(envelope), payload);
            if (ReturnWrongLength) values = [];
            return true;
        }
        public byte[] Serialize(IObjectEnvelope<T> envelope)
        {
            Ordinary++;
            return _inner.Serialize(envelope);
        }
        public IObjectEnvelope<T> Deserialize(byte[] data) { Interlocked.Increment(ref Decodes); return _inner.Deserialize(data); }
        public long ReadRevision(ReadOnlyMemory<byte> data) => _inner.ReadRevision(data);
        public ValueTask<long> ReadRevisionAsync(Stream source, CancellationToken token = default)
            => _inner.ReadRevisionAsync(source, token);
    }

    [StorageScope(VersionTag = "1.0.0"), SearchIndex]
    public interface INotice : IStoredContract<INotice>
    {
        int Score { get; set; }
        string? Name { get; set; }
    }

    public sealed class Notice : INotice
    {
        public int Score { get; set; }
        public string? Name { get; set; }
        [IgnoreDataMember] public IObjectEnvelope<INotice>? Envelope { get; private set; }
    }

    private sealed record NoticeConfig(string DataRoot, StoragePolicy StoragePolicy) : IDbContractConfigDto<INotice>
    {
        public string EnvelopeDICacheKey => "notice";
        public string ContractName => "notice";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => ContractRepositoryType.None;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SerializedIndexValues_OnlyReusesCompleteNotificationBaselines(bool enabled)
    {
        using var root = new ScratchDirectory();
        var policy = Policy() with { CaptureSerializedIndexValues = enabled };
        var config = new NoticeConfig(root.Path, policy);
        var services = new ServiceCollection();
        var spy = new RecordingWriter<INotice>(typeof(Notice));
        services.AddKeyedSingleton<IObjectSerializer<INotice>>(config.EnvelopeDICacheKey, spy);
        services.AddBlockRepository(config, storagePolicy: policy, runtimeTypeAllowlist: new(typeof(Notice)));
        await using var provider = services.BuildServiceProvider(true);
        var repo = provider.GetRequiredService<IRepository<INotice>>();
        await repo.InitializeAsync();
        var changes = new List<RepositoryChange<INotice>>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var subscription = provider.GetRequiredService<IRepositoryNotifications<INotice>>()
            .SubscribeChanged(change => { changes.Add(change); return default; }, x => true, receiveOwnWrites: true);
        await subscription.Ready.WaitAsync(timeout.Token);
        var first = await repo.SaveAsync(new Notice { Score = 12, Name = "early" });
        var current = await repo.SaveAsync(first);
        await subscription.WaitForIdleAsync(timeout.Token);
        Assert.AreEqual(0, changes.Count);
        var stale = await repo.SearchFirstAsync(x => x.Score == 12);
        current.Score = 16;
        current.Score = 12;
        int before = spy.Decodes;
        current = (await repo.SaveManyAsync([current]))[0];
        await subscription.WaitForIdleAsync(timeout.Token);
        Assert.AreEqual(0, changes.Count);
        Assert.AreEqual(enabled ? 0 : 2, spy.Decodes - before);
        before = spy.Decodes;
        current.Score = 27;
        current.Name = null;
        current = await repo.SaveAsync(current);
        current.Name = "unsaved";
        await subscription.WaitForIdleAsync(timeout.Token);
        Assert.AreEqual(enabled ? 1 : 3, spy.Decodes - before);
        Assert.AreEqual(enabled ? 4 : 0, spy.Captures);
        Assert.IsNull(changes.Single().Entity.Name);
        Assert.AreEqual(27, changes[0].Entity.Score);
        CollectionAssert.AreEqual(new[] { "Name", "Score" }, changes[0].ChangedProperties.ToArray());
        stale!.Score = -7;
        await Assert.ThrowsAsync<WriteConflictException<INotice>>(() => repo.SaveAsync(stale).AsTask());
        await subscription.WaitForIdleAsync(timeout.Token);
        Assert.AreEqual(1, changes.Count);
        Assert.IsFalse(subscription.Completion.IsCompleted);
    }

    [TestMethod]
    public async Task SerializedIndexValues_NotifiesChangesOutsideTheIndexes()
    {
        using var root = new ScratchDirectory();
        await using var provider = Build(false, root.Path, Policy() with { CaptureSerializedIndexValues = true });
        var repo = provider.GetRequiredService<IRepository<IComparisonItem>>();
        await repo.InitializeAsync();
        var changes = new List<RepositoryChange<IComparisonItem>>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var subscription = provider.GetRequiredService<IRepositoryNotifications<IComparisonItem>>()
            .SubscribeChanged(change => { changes.Add(change); return default; }, x => true, receiveOwnWrites: true);
        await subscription.Ready.WaitAsync(timeout.Token);
        var current = await repo.SaveAsync(ComparisonItem.Create(23));
        current = await repo.SaveAsync(current);
        current.Data[0] = 32;
        await repo.SaveAsync(current);
        await subscription.WaitForIdleAsync(timeout.Token);
        CollectionAssert.AreEqual(new[] { "Data" }, changes.Single().ChangedProperties.ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SerializedIndexValues_CommitOnceOrFallBackWithoutPublishingFailures(bool tree)
    {
        using var root = new ScratchDirectory();
        var policy = Policy() with { CaptureSerializedIndexValues = true, RepositoryNotifications = null };
        var services = new ServiceCollection();
        var config = new ComparisonConfig(root.Path, ContractRepositoryType.None, policy);
        var spy = new RecordingWriter<IComparisonItem>(typeof(ComparisonItem));
        services.AddKeyedSingleton<IObjectSerializer<IComparisonItem>>("block-comparison", spy);
        if (tree)
            services.AddOrderedTreeRepository(config, storagePolicy: policy, storageIdentityFactory: new ComparisonIdentity(),
                runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        else
            services.AddBlockRepository(config, storagePolicy: policy, storageIdentityFactory: new ComparisonIdentity(),
                runtimeTypeAllowlist: new(typeof(ComparisonItem)));
        await using (var provider = services.BuildServiceProvider(true))
        {
            var db = provider.GetRequiredService<IRepository<IComparisonItem>>();
            await db.InitializeAsync();
            var items = await db.SaveManyAsync(Enumerable.Range(1, 4).Select(ComparisonItem.Create));
            Assert.AreEqual(4, spy.Captures);
            Assert.AreEqual(0, spy.Ordinary);
            var stale = await db.SearchFirstAsync(x => x.Score == 2);
            items[1].Score = 200;
            items[1].Name = null!;
            var committed = await db.SaveAsync(items[1]);
            Assert.AreEqual(5, spy.Captures);
            Assert.AreEqual(200, (await db.SearchFirstAsync(x => x.Name == null))!.Score);
            Assert.IsNull(await db.SearchFirstAsync(x => x.Score == 2));
            stale!.Score = 999;
            await Assert.ThrowsAsync<WriteConflictException<IComparisonItem>>(() => db.SaveAsync(stale).AsTask());
            Assert.AreEqual(5, spy.Captures);
            Assert.IsNull(await db.SearchFirstAsync(x => x.Score == 999));
            spy.ReturnWrongLength = true;
            committed.Score = 201;
            await Assert.ThrowsAsync<InvalidDataException>(() => db.SaveAsync(committed).AsTask());
            Assert.IsNotNull(await db.SearchFirstAsync(x => x.Score == 200));
            Assert.IsNull(await db.SearchFirstAsync(x => x.Score == 201));
            spy.RejectLayout = true;
            committed.Score = 202;
            await db.SaveAsync(committed);
            Assert.AreEqual(1, spy.Ordinary);
            Assert.AreEqual(committed.Id, (await db.SearchFirstAsync(x => x.Score == 202))!.Id);
            Assert.IsTrue(await db.DeleteAsync(items[0]));
            Assert.IsNull(await db.SearchFirstAsync(x => x.Score == 1));
        }
        await using var reopened = Build(tree, root.Path, Policy());
        var repo = reopened.GetRequiredService<IRepository<IComparisonItem>>();
        await repo.InitializeAsync();
        Assert.IsNull(await repo.SearchFirstAsync(x => x.Score == 201));
        Assert.AreEqual((byte)2, (await repo.SearchFirstAsync(x => x.Score == 202))!.Data[0]);
    }
}
