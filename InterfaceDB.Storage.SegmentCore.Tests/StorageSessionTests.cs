using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Storage.Abstractions.Files;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Storage.Abstractions.Records;
using Idb.Storage.SegmentCore.Sessions;
using InterfaceDB.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Idb.Storage.SegmentCore.Tests;

public sealed partial class SegmentCoreProviderTests
{
    [TestMethod]
    public async Task StorageSession_KeepsAtomicityOwnershipAndWindowContract()
    {
        using var root = new ProviderTemporaryDirectory();
        await RecordSessionContract.VerifyAsync<SegmentCoreRecord>(
            async () => await SegmentCoreSessionFactory.Instance.OpenAsync(root.Path, ProviderOptions().StoreOptions),
            static item => item.Key, static item => item.Payload);
    }

    [TestMethod]
    public async Task StorageSession_PublicTransactionsCannotTakeBufferOwnership()
    {
        using var root = new ProviderTemporaryDirectory();
        await using var store = await SegmentCoreStore.OpenAsync(root.Path, ProviderOptions().StoreOptions);
        await using var transaction = await store.BeginTransactionAsync();
        Assert.IsFalse(transaction is IOwnedRecordBatch);
    }

    [TestMethod]
    public async Task StorageSession_ResolvesFactoryByDatabaseAndDisposesOnShutdown()
    {
        using var root = new ProviderTemporaryDirectory();
        var config = new ProviderConfig(root.Path);
        var services = new ServiceCollection();
        var keyed = new TrackingSessionFactory();
        var fallback = new TrackingSessionFactory();
        services.AddSingleton<IStorageSessionFactory<SegmentCoreOptions, ISegmentCoreSession>>(fallback);
        services.AddKeyedSingleton<IStorageSessionFactory<SegmentCoreOptions, ISegmentCoreSession>>(config.EnvelopeDICacheKey, keyed);
        services.AddSegmentCoreRepository<IProviderRecord>(config, ProviderOptions(), config.StoragePolicy, new ProviderIdentityFactory());
        await using (var provider = services.BuildServiceProvider())
        {
            var repository = provider.GetRequiredService<IRepository<IProviderRecord>>();
            await repository.InitializeAsync();
            await repository.InitializeAsync();
            Assert.AreEqual(1, keyed.Opened);
            Assert.AreEqual(0, fallback.Opened);
        }

        // A leaked session would still hold the exclusive writer lease.
        Assert.IsNotNull(keyed.Directory);
        await using var reopened = await SegmentCoreSessionFactory.Instance.OpenAsync(keyed.Directory, ProviderOptions().StoreOptions);
        Assert.AreEqual(0, await reopened.CountAsync());
    }

    [TestMethod]
    public async Task StorageSession_CustomWindowReaderIsKeyedAndShortReadsAreRejected()
    {
        using var root = new ProviderTemporaryDirectory();
        var config = new ProviderConfig(root.Path);
        var services = new ServiceCollection();
        var keyed = new WindowProbe();
        var fallback = new WindowProbe();
        services.AddSingleton<ISegmentWindowReader>(fallback);
        services.AddKeyedSingleton<ISegmentWindowReader>(config.EnvelopeDICacheKey, keyed);
        services.AddSegmentCoreRepository<IProviderRecord>(config, ProviderOptions(), config.StoragePolicy, new ProviderIdentityFactory());
        await using var provider = services.BuildServiceProvider();
        var envelopes = provider.GetRequiredService<IEnvelopeRepository<IProviderRecord>>();
        var batch = (IBatchedEnvelopeRepository<IProviderRecord>)envelopes;
        var saved = await envelopes.WriteManyAsync(CreateRecords(12));
        var keys = saved.Select(item => item.Envelope!.EnvelopeCacheKey).Reverse().ToArray();
        var results = await batch.GetPhysicalManyAsync(keys);
        CollectionAssert.AreEqual(keys, results.Select(item => item.EnvelopeCacheKey).ToArray());
        Assert.IsGreaterThan(0, keyed.Calls);
        Assert.AreEqual(0, fallback.Calls);

        keyed.ShortRead = true;
        await Assert.ThrowsExactlyAsync<ObjectLog.ObjectLogCorruptionException>(() => batch.GetPhysicalManyAsync(keys).AsTask());
        var beforeVerification = keyed.Calls;
        var maintenance = provider.GetRequiredService<ISegmentCoreRepositoryMaintenance<IProviderRecord>>();
        Assert.IsTrue((await maintenance.VerifyIntegrityAsync()).IsValid);
        Assert.AreEqual(beforeVerification, keyed.Calls);
        keyed.ShortRead = false;
        Assert.AreEqual(keys.Length, (await batch.GetPhysicalManyAsync(keys)).Count);
    }

    private sealed class TrackingSessionFactory : IStorageSessionFactory<SegmentCoreOptions, ISegmentCoreSession>
    {
        public int Opened { get; private set; }
        public string? Directory { get; private set; }

        public ValueTask<ISegmentCoreSession> OpenAsync(string directory, SegmentCoreOptions options, CancellationToken cancellationToken)
        {
            Directory = directory;
            Opened++;
            return SegmentCoreSessionFactory.Instance.OpenAsync(directory, options, cancellationToken);
        }
    }
}
