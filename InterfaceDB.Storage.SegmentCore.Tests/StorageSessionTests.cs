using Idb.Diagnostics;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Storage.SegmentCore.ObjectLog;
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
        Assert.IsFalse(transaction is IImmutableJournalBatch);
        byte[] source = [1, 2, 3];
        await transaction.SaveAsync("entry", source);
        Array.Clear(source);
        await transaction.CommitAsync();
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await store.GetAsync("entry"));
    }

    [TestMethod]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit, 0)]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit, 65536)]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog, 0)]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog, 65536)]
    public async Task StorageSession_JournalOnlySharesVerifiedImmutableBytes(SegmentCoreTransactionProtocol protocol, int syncLimit)
    {
        using var root = new ProviderTemporaryDirectory();
        var telemetry = new JournalReadObserver();
        var options = new SegmentCoreOptions
        {
            TransactionProtocol = protocol, ReadOptions = new() { SynchronousPointReadMaximumBytes = syncLimit },
            Telemetry = telemetry
        };
        IStorageSessionFactory<SegmentCoreOptions, IWindowedJournalSession> factory = SegmentCoreSessionFactory.Instance;
        byte[] history = [1, 2, 3], stale = [1, 2, 4], canceled = [4, 5, 6];
        await using (var session = await factory.OpenAsync(root.Path, options))
        {
            var reader = (IVerifiedJournalReader)session;
            Assert.IsNull(await reader.ReadVerifiedAsync("history", history, default));
            await using (var batch = await session.BeginBatchAsync())
            {
                Assert.IsFalse(batch is IOwnedRecordBatch);
                byte[] data = [7, 8, 9];
                await batch.SaveAsync("data", data);
                Array.Clear(data);
                await ((IImmutableJournalBatch)batch).SaveJournalAsync("history", history, default);
                Assert.IsNull(await session.GetAsync("data"));
                Assert.IsNull(await reader.ReadVerifiedAsync("history", history, default));
                await batch.CommitAsync();
            }

            var reads = telemetry.Reads;
            Assert.AreSame(history, await reader.ReadVerifiedAsync("history", history, default));
            Assert.AreEqual(reads + 1, telemetry.Reads);
            var mismatch = await reader.ReadVerifiedAsync("history", stale, default);
            CollectionAssert.AreEqual(history, mismatch);
            Assert.AreNotSame(stale, mismatch);
            Assert.AreNotSame(history, mismatch);
            Array.Clear(mismatch!);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 4 }, stale);
            var normal = await session.GetAsync("history");
            Assert.AreNotSame(history, normal);
            Array.Clear(normal!);
            Assert.AreSame(history, await reader.ReadVerifiedAsync("history", history, default));
            await using (var batch = await session.BeginBatchAsync())
            {
                using var stop = new CancellationTokenSource();
                stop.Cancel();
                var journal = (IImmutableJournalBatch)batch;
                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    journal.SaveJournalAsync("history", canceled, stop.Token).AsTask());
                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    reader.ReadVerifiedAsync("history", history, stop.Token).AsTask());
                await batch.DeleteAsync("data");
                await journal.SaveJournalAsync("history", canceled, default);
                // Uncommitted disposal must preserve both records.
            }
            CollectionAssert.AreEqual(new byte[] { 4, 5, 6 }, canceled);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, history);
        }
        await using var reopened = await factory.OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(new byte[] { 7, 8, 9 }, await reopened.GetAsync("data"));
        Assert.AreSame(history, await ((IVerifiedJournalReader)reopened).ReadVerifiedAsync("history", history, default));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(65536)]
    public async Task StorageSession_MatchingCandidateCannotBypassKeyOrFrameValidation(int syncLimit)
    {
        using var root = new ProviderTemporaryDirectory();
        var candidate = "journal"u8.ToArray();
        StripedObjectLogRecordAddress address;
        await using (var writer = await StripedObjectLogProbeWriter.OpenAsync(root.Path, new() { StripeCount = 2 }))
            address = await writer.AppendAsync("history", candidate);

        var options = new SegmentCoreReadOptions { SynchronousPointReadMaximumBytes = syncLimit };
        using (var reader = new ObjectLogRecordReader(root.Path, options))
        {
            Assert.AreSame(candidate, await reader.ReadPayloadAsync("history", address, default, candidate));
            await Assert.ThrowsAsync<ObjectLogCorruptionException>(() =>
                reader.ReadPayloadAsync("another", address, default, candidate).AsTask());
        }

        // Damage only the commit marker. The payload still exactly matches the candidate.
        var path = SegmentCoreIndependentFiles.Resolve(root.Path, address.Stripe, address.Address.SegmentId);
        using (var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            var offset = address.Address.Offset + address.Address.FrameLength - 1;
            byte[] value = new byte[1];
            Assert.AreEqual(1, RandomAccess.Read(handle, value, offset));
            value[0] ^= 0x80;
            RandomAccess.Write(handle, value, offset);
        }
        using var check = new ObjectLogRecordReader(root.Path, options);
        await Assert.ThrowsAsync<ObjectLogCorruptionException>(() =>
            check.ReadPayloadAsync("history", address, default, candidate).AsTask());
    }

    private sealed class JournalReadObserver : IDatabaseTelemetry
    {
        public bool IsEnabled => true;
        public int Reads;
        public void AdjustGauge(DatabaseGauge gauge, long delta) { }
        public void TryRecord(in DatabaseObservation observation)
        {
            if (observation.Component == DatabaseComponent.SegmentCore && observation.Operation == DatabaseOperation.Read)
                Interlocked.Increment(ref Reads);
        }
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
