using System.Security.Cryptography;
using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Encryption;
using Idb.Libraries.Implementation.Extensions;
using Idb.Libraries.Implementation.Maintenance;
using Idb.Libraries.Abstractions.Services.Migrations;
using Idb.Storage.SegmentCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Idb.Storage.AtlasCore.Tests;

[TestClass]
public sealed class RecordRollbackTests
{
    [StorageScope(VersionTag = "1.0.0")]
    public interface IEntry : IStoredContract<IEntry>
    {
        string Text { get; set; }
    }

    public sealed class Entry : IEntry
    {
        public string Text { get; set; } = "";
        public IObjectEnvelope<IEntry>? Envelope { get; private set; }
    }

    private sealed class Keys : IRotatingKeyProvider
    {
        public string Current { get; set; } = "original";
        public string GetActiveKeyId() => Current;
        public ReadOnlyMemory<byte> GetCurrentKey() => GetKey(Current);
        public ReadOnlyMemory<byte> GetKey(string id) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id));
    }

    private sealed record Config(string DataRoot, ContractRepositoryType RepositoryType, StoragePolicy StoragePolicy)
        : IDbContractConfigDto<IEntry>
    {
        public string EnvelopeDICacheKey => "test";
        public string ContractName => "entry";
        public string ActiveVersion => "1.0.0";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.FileSystem)]
    [DataRow(ContractRepositoryType.SegmentCore)]
    [DataRow(ContractRepositoryType.AtlasCore)]
    public void RegistrationRejectsAnOverrideThatWouldDropOrReplaceTheRequiredWitness(ContractRepositoryType type)
    {
        using var root = new HybridPartitionTests.Temp();
        var required = FileRecordRollbackAnchor.Create(Path.Combine(root.Path, "first"));
        var alternative = FileRecordRollbackAnchor.Create(Path.Combine(root.Path, "second"));
        var policy = StoragePolicy.Default with { RollbackAnchor = required };
        var config = new Config(Path.Combine(root.Path, "db"), type, policy);
        void Register(IServiceCollection services, Config model, StoragePolicy? supplied)
        {
            switch (type)
            {
                case ContractRepositoryType.FileSystem: services.AddFileRepository<IEntry>(model, storagePolicy: supplied); break;
                case ContractRepositoryType.SegmentCore: services.AddSegmentCoreRepository<IEntry>(model, storagePolicy: supplied); break;
                case ContractRepositoryType.AtlasCore: services.AddAtlasCoreRepository<IEntry>(model, storagePolicy: supplied); break;
                default: throw new ArgumentOutOfRangeException(nameof(type));
            }
        }

        Assert.Throws<InvalidOperationException>(() => Register(new ServiceCollection(), config, StoragePolicy.Default));
        Assert.Throws<InvalidOperationException>(() => Register(new ServiceCollection(), config, policy with { RollbackAnchor = alternative }));
        var other = new ServiceCollection();
        other.AddKeyedSingleton(config.EnvelopeDICacheKey, StoragePolicy.Default);
        Assert.Throws<InvalidOperationException>(() => Register(other, config, null));

        var replacedLater = new ServiceCollection();
        Register(replacedLater, config, null);
        replacedLater.AddKeyedSingleton<StoragePolicy>(config.EnvelopeDICacheKey, (_, _) => StoragePolicy.Default);
        using (var late = replacedLater.BuildServiceProvider())
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                late.GetRequiredKeyedService<IEnvelopeRepository<IEntry>>(config.EnvelopeDICacheKey));
            StringAssert.Contains(error.Message, "Conflicting rollback policies");
        }

        var fromRegistration = new ServiceCollection();
        Register(fromRegistration, config with { StoragePolicy = StoragePolicy.Default }, policy);
        using (var direct = fromRegistration.BuildServiceProvider())
            Assert.AreSame(required, direct.GetRequiredKeyedService<StoragePolicy>(config.EnvelopeDICacheKey).RollbackAnchor);
        var same = new ServiceCollection();
        Register(same, config, policy with { HydrateOnInitialize = false });
        using var provider = same.BuildServiceProvider();
        var resolved = provider.GetRequiredKeyedService<StoragePolicy>(config.EnvelopeDICacheKey);
        Assert.AreSame(required, resolved.RollbackAnchor);
        Assert.IsFalse(resolved.HydrateOnInitialize);
        Assert.IsFalse(Directory.Exists(config.DataRoot));
    }

    private static ServiceProvider Build(Config config, Keys keys)
    {
        var services = new ServiceCollection();
        services.AddInterfaceDbAesGcmEncryption(config.EnvelopeDICacheKey, keys,
            new() { RotationMode = EncryptionRotationMode.ReencryptOnRead });
        switch (config.RepositoryType)
        {
            case ContractRepositoryType.FileSystem: services.AddFileRepository<IEntry>(config); break;
            case ContractRepositoryType.SegmentCore: services.AddSegmentCoreRepository<IEntry>(config); break;
            case ContractRepositoryType.AtlasCore: services.AddAtlasCoreRepository<IEntry>(config); break;
            default: throw new ArgumentOutOfRangeException(nameof(config));
        }
        return services.BuildServiceProvider();
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.FileSystem, false)]
    [DataRow(ContractRepositoryType.SegmentCore, false)]
    [DataRow(ContractRepositoryType.AtlasCore, false)]
    [DataRow(ContractRepositoryType.FileSystem, true)]
    [DataRow(ContractRepositoryType.SegmentCore, true)]
    [DataRow(ContractRepositoryType.AtlasCore, true)]
    public async Task IndependentWitnessRejectsReplayAcrossReopensAndRotation(ContractRepositoryType type, bool delete)
    {
        using var root = new HybridPartitionTests.Temp();
        var path = Path.Combine(root.Path, "witness");
        var data = Path.Combine(root.Path, "database");
        var keys = new Keys();
        var policy = StoragePolicy.Default with
        {
            HydrateOnInitialize = false, WatchStorageChanges = false,
            RollbackAnchor = FileRecordRollbackAnchor.Create(path),
            ObjectCacheMode = StorageObjectCacheMode.MetadataOnly
        };
        Config Open() => new(data, type, policy with { RollbackAnchor = FileRecordRollbackAnchor.Open(path) });
        string key, other;
        await using (var provider = Build(Open(), keys))
        {
            var repo = provider.GetRequiredService<IRepository<IEntry>>();
            var rows = await repo.SaveManyAsync([new Entry { Text = "one" }, new Entry { Text = "two" }]);
            key = rows[0].Envelope!.EnvelopeCacheKey;
            other = rows[1].Envelope!.EnvelopeCacheKey;
        }
        var original = await RawAsync(data, type, key);
        Assert.IsTrue(original.AsSpan().StartsWith("IDBE"u8));
        keys.Current = "rotated";
        await using (var provider = Build(Open(), keys))
        {
            var rows = provider.GetRequiredService<IEnvelopeRepository<IEntry>>();
            await rows.InitializeAsync();
            var first = (await rows.GetPhysicalAsync(key))!.ObjectInstance!;
            Assert.AreEqual("one", first.Text);
            if (delete) Assert.IsTrue(await rows.DeleteAsync(first));
        }
        if (!delete) CollectionAssert.AreNotEqual(original, await RawAsync(data, type, key));
        await using (var provider = Build(Open(), keys))
        {
            var rows = provider.GetRequiredService<IEnvelopeRepository<IEntry>>();
            await rows.InitializeAsync();
            var current = await rows.GetPhysicalAsync(key);
            if (delete) Assert.IsNull(current);
            else Assert.AreEqual("one", current!.ObjectInstance!.Text);
        }
        await RawAsync(data, type, key, original);
        await using var reopened = Build(Open(), keys);
        var envelopes = reopened.GetRequiredService<IEnvelopeRepository<IEntry>>();
        await envelopes.InitializeAsync();
        Assert.AreEqual("two", (await envelopes.GetPhysicalAsync(other))!.ObjectInstance!.Text);
        await Assert.ThrowsAsync<RecordRollbackException>(() => envelopes.GetPhysicalAsync(key).AsTask());
        if (envelopes is IBatchedEnvelopeRepository<IEntry> batched)
            await Assert.ThrowsAsync<RecordRollbackException>(() => batched.GetPhysicalManyAsync([other, key]).AsTask());
        await Assert.ThrowsAsync<RecordRollbackException>(async () =>
        {
            await foreach (var row in envelopes.EnumerateAsync())
                Assert.AreNotEqual(key, row.EnvelopeCacheKey);
        });
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.FileSystem)]
    [DataRow(ContractRepositoryType.SegmentCore)]
    [DataRow(ContractRepositoryType.AtlasCore)]
    public async Task MissingWitnessIsNotAnOrdinaryRecordMiss(ContractRepositoryType type)
    {
        using var root = new HybridPartitionTests.Temp();
        var path = Path.Combine(root.Path, "head");
        var config = new Config(Path.Combine(root.Path, "store"), type, StoragePolicy.Default with
        {
            RollbackAnchor = FileRecordRollbackAnchor.Create(path), HydrateOnInitialize = false,
            WatchStorageChanges = false, ObjectCacheMode = StorageObjectCacheMode.MetadataOnly
        });
        var keys = new Keys();
        string key;
        await using (var provider = Build(config, keys))
        {
            var repo = provider.GetRequiredService<IEnvelopeRepository<IEntry>>();
            await repo.InitializeAsync();
            key = (await repo.WriteAsync(new Entry { Text = "present" })).Envelope!.EnvelopeCacheKey;
        }
        await using var reopened = Build(config, keys);
        var reader = reopened.GetRequiredService<IEnvelopeRepository<IEntry>>();
        await reader.InitializeAsync();
        File.Delete(path);
        var ex = await Assert.ThrowsAsync<CryptographicException>(() => reader.GetPhysicalAsync(key).AsTask());
        Assert.IsInstanceOfType<FileNotFoundException>(ex.InnerException);
        await Assert.ThrowsAsync<CryptographicException>(() => reader.WriteAsync(new Entry { Text = "no" }).AsTask());
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public void WitnessRejectsMissingCorruptTruncatedAndOverlappingStores()
    {
        using var root = new HybridPartitionTests.Temp();
        var path = Path.Combine(root.Path, "heads");
        Assert.Throws<FileNotFoundException>(() => FileRecordRollbackAnchor.Open(path));
        var witness = FileRecordRollbackAnchor.Create(path);
        Assert.Throws<IOException>(() => FileRecordRollbackAnchor.Create(path));
        Assert.Throws<InvalidOperationException>(() => witness.ValidateStorageRoot(root.Path));
        var id = new string('A', 64);
        var digest = new string('B', 64);
        Assert.Throws<RecordRollbackException>(() => witness.Verify(new(id, digest)));
        witness.Commit([new(new(id, null), digest)]);
        witness.Verify(new(id, digest));
        Assert.Throws<RecordRollbackException>(() => witness.Verify(new(id, null)));
        var other = FileRecordRollbackAnchor.Open(path);
        var id2 = new string('E', 64);
        Assert.Throws<RecordRollbackException>(() => other.Commit(
            [new(new(id2, null), digest), new(new(id, null), digest)]));
        witness.Verify(new(id2, null));
        other.Verify(new(id2, null));
        other.Commit([new(new(id, digest), null)]);
        Assert.Throws<RecordRollbackException>(() => witness.Verify(new(id, digest)));
        witness.Verify(new(id, null));

        var original = File.ReadAllBytes(path);
        var damaged = original.ToArray();
        damaged[^1] ^= 1;
        File.WriteAllBytes(path, damaged);
        Assert.Throws<InvalidDataException>(() => FileRecordRollbackAnchor.Open(path));
        Assert.Throws<InvalidDataException>(() => witness.Verify(new(id, null)));
        File.WriteAllBytes(path, original[..^1]);
        Assert.Throws<InvalidDataException>(() => FileRecordRollbackAnchor.Open(path));
        Assert.Throws<InvalidDataException>(() => witness.Verify(new(id, null)));
        File.Delete(path);
        Assert.Throws<FileNotFoundException>(() => witness.Verify(new(id, null)));
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.FileSystem)]
    [DataRow(ContractRepositoryType.SegmentCore)]
    [DataRow(ContractRepositoryType.AtlasCore)]
    public async Task AnchorRejectsUnregisteredDataAndReportsPostCommitFailure(ContractRepositoryType type)
    {
        using var root = new HybridPartitionTests.Temp();
        var witness = FileRecordRollbackAnchor.Create(Path.Combine(root.Path, "head"));
        var anchor = new UnavailableCommit(witness);
        var config = new Config(Path.Combine(root.Path, "store"), type,
            StoragePolicy.Default with { RollbackAnchor = anchor, HydrateOnInitialize = false, WatchStorageChanges = false,
                ObjectCacheMode = StorageObjectCacheMode.StrongObject });
        var keys = new Keys();
        await using (var provider = Build(config, keys))
        {
            var envelopes = provider.GetRequiredService<IEnvelopeRepository<IEntry>>();
            await envelopes.InitializeAsync();
            var first = await envelopes.WriteAsync(new Entry { Text = "ok" });
            first.Text = "requires recovery";
            anchor.FailCommit = true;
            var error = await Assert.ThrowsAsync<RollbackAnchorCommitException>(() => envelopes.WriteAsync(first).AsTask());
            Assert.IsInstanceOfType<IOException>(error.InnerException);
            var key = first.Envelope!.EnvelopeCacheKey;
            await Assert.ThrowsAsync<CryptographicException>(() => envelopes.GetPhysicalAsync(key).AsTask());
            await Assert.ThrowsAsync<CryptographicException>(async () =>
            {
                await foreach (var record in envelopes.EnumerateAsync()) Assert.Fail("A stale entry escaped after an uncertain write.");
            });
            await Assert.ThrowsAsync<CryptographicException>(() => envelopes.WriteAsync(new Entry { Text = "blocked" }).AsTask());
            Assert.AreEqual(2, anchor.Attempts);
        }
        await using var reopened = Build(config, keys);
        var reader = reopened.GetRequiredService<IEnvelopeRepository<IEntry>>();
        await reader.InitializeAsync();
        await Assert.ThrowsAsync<RecordRollbackException>(async () =>
        {
            await foreach (var unused in reader.EnumerateAsync()) Assert.Fail("Unconfirmed data escaped.");
        });
    }

    private sealed class UnavailableCommit(IRecordRollbackAnchor inner) : IRecordRollbackAnchor
    {
        public int Attempts { get; private set; }
        public bool FailCommit { get; set; }
        public void Verify(RecordFingerprint current) => inner.Verify(current);
        public void Commit(IReadOnlyList<RecordFingerprintChange> changes)
        {
            Attempts++;
            if (FailCommit) throw new IOException("Injected witness outage.");
            inner.Commit(changes);
        }
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.FileSystem)]
    [DataRow(ContractRepositoryType.SegmentCore)]
    [DataRow(ContractRepositoryType.AtlasCore)]
    public async Task ConcurrentUpdatesAndReadsNeverObserveAPartiallyPublishedHead(ContractRepositoryType type)
    {
        using var root = new HybridPartitionTests.Temp();
        var witness = FileRecordRollbackAnchor.Create(Path.Combine(root.Path, "heads"));
        var config = new Config(Path.Combine(root.Path, "store"), type, StoragePolicy.Default with
        {
            WatchStorageChanges = false, RollbackAnchor = witness, HydrateOnInitialize = false
        });
        var keys = new Keys();
        await using var provider = Build(config, keys);
        var envelopes = provider.GetRequiredService<IEnvelopeRepository<IEntry>>();
        await envelopes.InitializeAsync();
        var original = await envelopes.WriteAsync(new Entry { Text = "start" });
        var key = original.Envelope!.EnvelopeCacheKey;
        var reader = Task.Run(async () =>
        {
            for (var i = 0; i < 16; i++)
            {
                var row = await envelopes.GetPhysicalAsync(key);
                Assert.IsNotNull(row?.ObjectInstance?.Text);
            }
        });
        var current = original;
        for (var i = 0; i < 8; i++)
        {
            current.Text = "saved-" + i;
            current = await envelopes.WriteAsync(current);
        }
        await reader.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual("saved-7", (await envelopes.GetPhysicalAsync(key))!.ObjectInstance!.Text);
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.FileSystem)]
    [DataRow(ContractRepositoryType.SegmentCore)]
    [DataRow(ContractRepositoryType.AtlasCore)]
    public async Task OfflineEnrollmentWorksWithRegularRepositoryRegistration(ContractRepositoryType type)
    {
        using var root = new HybridPartitionTests.Temp();
        var source = Path.Combine(root.Path, "data");
        var target = Path.Combine(root.Path, "target");
        var witness = Path.Combine(root.Path, "independent");
        var policy = StoragePolicy.Default with { HydrateOnInitialize = false, WatchStorageChanges = false };
        var config = new Config(source, type, policy);
        var keys = new Keys();
        string key;
        long revision;
        await using (var provider = Build(config, keys))
        {
            var repo = provider.GetRequiredService<IRepository<IEntry>>();
            var rows = await repo.SaveManyAsync([new Entry { Text = "first" }, new Entry { Text = "second" }]);
            key = rows[0].Envelope!.EnvelopeCacheKey;
            revision = rows[0].Envelope!.RevisionTimestampUtcMicroseconds;
        }
        var bytes = await RawAsync(source, type, key);
        ILegacyStoreAdapter adapter = type switch
        {
            ContractRepositoryType.FileSystem => new LegacyFileStoreAdapter(),
            ContractRepositoryType.SegmentCore => new LegacySegmentCoreStoreAdapter(),
            _ => new LegacyAtlasCoreStoreAdapter()
        };
        var work = Directory.CreateDirectory(Path.Combine(root.Path, "work")).FullName;
        var tool = new LegacyStoreMigration<IEntry>(config, adapter, new(typeof(Entry)), work, keys);
        var plan = await tool.InventoryAsync();
        Assert.IsTrue(plan.CanConvert);
        Assert.AreEqual(2, plan.Records.Count);
        var result = await tool.ConvertAsync(target, plan.InventorySha256, FileRecordRollbackAnchor.Create(witness));
        Assert.AreEqual(2, result.Unchanged);
        Assert.AreEqual(2, result.Verified);
        Config Reopen() => new(target, type, policy with { RollbackAnchor = FileRecordRollbackAnchor.Open(witness) });
        await using (var provider = Build(Reopen(), keys))
        {
            var reader = provider.GetRequiredService<IEnvelopeRepository<IEntry>>();
            await reader.InitializeAsync();
            var saved = (await reader.GetPhysicalAsync(key))!.ObjectInstance!;
            Assert.AreEqual("first", saved.Text);
            Assert.AreEqual(revision, saved.Envelope!.RevisionTimestampUtcMicroseconds);
            saved.Text = "updated";
            var update = await reader.WriteAsync(saved);
            Assert.IsGreaterThan(revision, update.Envelope!.RevisionTimestampUtcMicroseconds);
        }
        var protectedSource = Reopen();
        Assert.Throws<InvalidOperationException>(() => new LegacyStoreMigration<IEntry>(
            protectedSource, adapter, new(typeof(Entry)), work, keys, sourcePolicy: StoragePolicy.Default));
        var fromRegistration = new LegacyStoreMigration<IEntry>(protectedSource with { StoragePolicy = policy },
            adapter, new(typeof(Entry)), work, keys, sourcePolicy: protectedSource.StoragePolicy);
        var targetTool = new LegacyStoreMigration<IEntry>(protectedSource, adapter, new(typeof(Entry)), work, keys);
        var inventory = await targetTool.InventoryAsync();
        Assert.IsTrue(inventory.CanConvert);
        await Assert.ThrowsAsync<InvalidOperationException>(() => targetTool.ConvertAsync(
            Path.Combine(root.Path, "unprotected"), inventory.InventorySha256));
        await RawAsync(target, type, key, bytes);
        Assert.IsFalse((await targetTool.InventoryAsync()).CanConvert);
        Assert.IsFalse((await fromRegistration.InventoryAsync()).CanConvert);
        await using var reopened = Build(Reopen(), keys);
        var rowsAfterReplay = reopened.GetRequiredService<IEnvelopeRepository<IEntry>>();
        await rowsAfterReplay.InitializeAsync();
        await Assert.ThrowsAsync<RecordRollbackException>(() => rowsAfterReplay.GetPhysicalAsync(key).AsTask());
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.FileSystem)]
    [DataRow(ContractRepositoryType.SegmentCore)]
    [DataRow(ContractRepositoryType.AtlasCore)]
    public async Task RepositoryAwaitsWitnessAndVerifiesMissingKeysInTheSameBatch(ContractRepositoryType type)
    {
        using var root = new HybridPartitionTests.Temp();
        var witness = new AsyncWitness(FileRecordRollbackAnchor.Create(Path.Combine(root.Path, "heads")));
        var config = new Config(Path.Combine(root.Path, "store"), type, StoragePolicy.Default with
        {
            WatchStorageChanges = false, HydrateOnInitialize = false, RollbackAnchor = witness
        });
        await using var provider = Build(config, new Keys());
        var envelopes = provider.GetRequiredService<IEnvelopeRepository<IEntry>>();
        await envelopes.InitializeAsync();
        var one = await envelopes.WriteAsync(new Entry { Text = "one" });
        var two = await envelopes.WriteAsync(new Entry { Text = "two" });
        Assert.AreEqual(2, witness.Commits);
        var first = one.Envelope!.EnvelopeCacheKey;
        var second = two.Envelope!.EnvelopeCacheKey;
        var checks = witness.Checks;
        Assert.AreEqual("one", (await envelopes.GetPhysicalAsync(first))!.ObjectInstance!.Text);
        Assert.IsGreaterThan(checks, witness.Checks);
        if (type == ContractRepositoryType.FileSystem) return;

        var batch = (IBatchedEnvelopeRepository<IEntry>)envelopes;
        var calls = witness.Batches;
        var results = await batch.GetPhysicalManyAsync([first, "absent", second]);
        Assert.HasCount(2, results);
        Assert.AreEqual(calls + 1, witness.Batches);
        Assert.HasCount(3, witness.LastBatch);
        Assert.AreEqual(1, witness.LastBatch.Count(record => record.PayloadDigest is null));
        witness.RejectBatch = true;
        await Assert.ThrowsAsync<CryptographicException>(() => batch.GetPhysicalManyAsync([first, second]).AsTask());
    }

    private sealed class AsyncWitness(IRecordRollbackAnchor inner) : IRecordRollbackAnchor
    {
        public int Checks { get; private set; }
        public int Commits { get; private set; }
        public int Batches { get; private set; }
        public bool RejectBatch { get; set; }
        public RecordFingerprint[] LastBatch { get; private set; } = [];

        public void ValidateStorageRoot(string root) => inner.ValidateStorageRoot(root);
        public void Verify(RecordFingerprint current) => Assert.Fail("Synchronous verify in a repository.");
        public void Commit(IReadOnlyList<RecordFingerprintChange> changes) => Assert.Fail("Synchronous commit in a repository.");

        public ValueTask VerifyAsync(RecordFingerprint current, CancellationToken cancellationToken = default)
        {
            Checks++;
            return inner.VerifyAsync(current, cancellationToken);
        }

        public async ValueTask VerifyManyAsync(IReadOnlyList<RecordFingerprint> records, CancellationToken cancellationToken = default)
        {
            Batches++;
            LastBatch = records.ToArray();
            await Task.Yield();
            if (RejectBatch) throw new FileNotFoundException("Missing witness.");
            await inner.VerifyManyAsync(records, cancellationToken);
        }

        public async ValueTask CommitAsync(IReadOnlyList<RecordFingerprintChange> changes)
        {
            await Task.Yield();
            await inner.CommitAsync(changes);
            Commits++;
        }
    }

    [TestMethod]
    public async Task RetainedFileEditRejectsReplayOfOlderAuthenticatedHistory()
    {
        using var root = new HybridPartitionTests.Temp();
        var data = Path.Combine(root.Path, "db");
        var config = new Config(data, ContractRepositoryType.FileSystem, StoragePolicy.Default with
        {
            RollbackAnchor = FileRecordRollbackAnchor.Create(Path.Combine(root.Path, "anchor")),
            WatchStorageChanges = false, RetainedVersions = new()
        });
        await using var provider = Build(config, new Keys());
        var repo = provider.GetRequiredService<IRepository<IEntry>>();
        var first = await repo.SaveAsync(new Entry { Text = "first" });
        var key = first.Envelope!.EnvelopeCacheKey;
        var old = await File.ReadAllBytesAsync(Path.Combine(data, "1.0.0", key + ".mpk"));
        first.Text = "later";
        var later = await repo.SaveAsync(first);
        await using var edit = await repo.BeginEditAsync(key);
        Assert.AreEqual("later", (await edit.ReadOriginalAsync()).Text);
        later.Text = "third";
        await repo.SaveAsync(later);
        Assert.AreEqual("later", (await edit.ReadOriginalAsync()).Text);
        var file = Directory.EnumerateFiles(Path.Combine(data, ".idb-history"), "*.version", SearchOption.AllDirectories).Single();
        await File.WriteAllBytesAsync(file, old);
        await Assert.ThrowsAsync<RecordRollbackException>(() => edit.ReadOriginalAsync().AsTask());
    }

    private static async Task<byte[]> RawAsync(string data, ContractRepositoryType type, string key, byte[]? replacement = null)
    {
        if (type == ContractRepositoryType.SegmentCore)
        {
            await using var store = await SegmentCoreStore.OpenAsync(Path.Combine(data, ".segment-core", "1.0.0"), new SegmentCoreRepositoryOptions().StoreOptions);
            if (replacement is not null) await store.SaveAsync(key, replacement);
            return (await store.GetAsync(key))!;
        }
        if (type == ContractRepositoryType.AtlasCore)
        {
            await using var store = await AtlasCoreStore.OpenAsync(Path.Combine(data, ".atlas-core", "1.0.0"));
            if (replacement is not null) await store.SaveAsync(key, replacement);
            return (await store.GetAsync(key))!;
        }
        var file = Path.Combine(data, "1.0.0", key + ".mpk");
        if (replacement is not null) await File.WriteAllBytesAsync(file, replacement);
        return await File.ReadAllBytesAsync(file);
    }
}
