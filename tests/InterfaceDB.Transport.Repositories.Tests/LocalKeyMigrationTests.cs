using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Encryption;
using Idb.Libraries.Implementation.Extensions;
using Idb.Libraries.Implementation.Serialization;
using Idb.Serialization.Protobuf;
using Idb.Storage.AtlasCore;
using Idb.Storage.SegmentCore;
using Idb.Transport;
using Idb.Transport.Repositories;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Meta;

namespace InterfaceDB.Transport.Tests;

public sealed partial class TcpRepositoryTests
{
    [StorageAccess(StorageAccessMode.User)]
    [StorageScope(VersionTag = "1.0.0")]
    public interface ILocalSecret : IStoredContract<ILocalSecret>
    {
        [SearchIndex] string Name { get; set; }
        [EncryptedStorageField] int Score { get; set; }
        [EncryptedStorageField] string? Text { get; set; }
    }

    [MessagePackObject(keyAsPropertyName: true, AllowPrivate = true)]
    public sealed class LocalSecret : ILocalSecret
    {
        public string Name { get; set; } = "";
        public int Score { get; set; }
        public string? Text { get; set; }
        [IgnoreMember] public IObjectEnvelope<ILocalSecret>? Envelope { get; private set; }
    }

    private sealed record LocalSecretConfig(string DataRoot, ContractRepositoryType RepositoryType,
        StoragePolicy StoragePolicy) : IDbContractConfigDto<ILocalSecret>
    {
        public string EnvelopeDICacheKey => "notes";
        public string ContractName => "LocalSecret";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? ActiveVersion => "1.0.0";
    }

    [TestMethod]
    [DataRow("loose.mpk")]
    [DataRow("0.9.0/older.mpk")]
    [DataRow("1.0.0/nested/other.mpk")]
    [DataRow("0.9.0/older.mpk.pending.001.ready")]
    public async Task ManagedKeys_FileRefusesToSkipLiveDataOutsideItsGeneration(string extra)
    {
        var config = new LocalSecretConfig(_root, ContractRepositoryType.FileSystem,
            StoragePolicy.Default with { WatchStorageChanges = false });
        ServiceProvider Open(IEncryptor encryption)
        {
            var services = new ServiceCollection();
            services.AddInterfaceDbEncryption(config.EnvelopeDICacheKey, encryption);
            services.AddFileRepository(config, runtimeTypeAllowlist: new(typeof(LocalSecret)));
            return services.BuildServiceProvider();
        }
        var previous = new TestScopeKeys();
        string path;
        await using (var original = Open(new AesGcmEncryptor(previous)))
        {
            var db = original.GetRequiredKeyedService<IRepository<ILocalSecret>>("notes");
            path = (await db.SaveAsync(new LocalSecret { Name = "stay", Text = "secret" })).Envelope!.Location!;
        }
        var before = await File.ReadAllBytesAsync(path);
        var other = Path.Combine(_root, extra);
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        await File.WriteAllBytesAsync(other, before);
        var scope = RepositoryKeyScope.ForApprovedPartition<ILocalSecret>("people", InterfaceManifest<ILocalSecret>(),
            DataAccessScope.Partitioned("issuer", "alice"));
        await using var services = Open(scope.CreateEncryptor(new TestScopeKeys()));
        var change = services.GetRequiredKeyedService<IEncryptionKeyMigration<ILocalSecret>>("notes");
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await change.MigrateKeysAsync(previous));
        CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(path));
        CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(other));
        var history = Path.Combine(_root, ".idb-history", "unchanged.mpk");
        Directory.CreateDirectory(Path.GetDirectoryName(history)!);
        File.Move(other, history);
        Assert.AreEqual(new EncryptionRotationResult(1, 1, 0), await change.MigrateKeysAsync(previous));
        CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(history));
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.FileSystem, false)]
    [DataRow(ContractRepositoryType.SegmentCore, false)]
    [DataRow(ContractRepositoryType.AtlasCore, false)]
    [DataRow(ContractRepositoryType.FileSystem, true)]
    [DataRow(ContractRepositoryType.SegmentCore, true)]
    [DataRow(ContractRepositoryType.AtlasCore, true)]
    public async Task ManagedKeys_LocalMaintenancePreservesFieldsRollbackAnchorsAndIndexes(
        ContractRepositoryType engine, bool protobuf)
    {
        Directory.CreateDirectory(_root);
        var witness = Path.Combine(_root, "trusted.heads");
        var path = Path.Combine(_root, "data");
        var previous = new TestScopeKeys();
        var originalKey = previous.Keys[previous.Active];
        var keys = new TestScopeKeys();
        var scope = RepositoryKeyScope.ForApprovedPartition<ILocalSecret>("people", InterfaceManifest<ILocalSecret>(),
            DataAccessScope.Partitioned("issuer", "alice"));
        ServiceProvider Open(bool initial = false)
        {
            var anchor = initial ? FileRecordRollbackAnchor.Create(witness) : FileRecordRollbackAnchor.Open(witness);
            var config = new LocalSecretConfig(path, engine, StoragePolicy.Default with
            {
                WatchStorageChanges = false, DurabilityMode = StorageDurabilityMode.Durable, RollbackAnchor = anchor
            });
            IEncryptor encryption = initial ? new AesGcmEncryptor(previous) : scope.CreateEncryptor(keys);
            var services = new ServiceCollection();
            services.AddInterfaceDbEncryption(config.EnvelopeDICacheKey, encryption);
            if (protobuf)
            {
                var schema = RuntimeTypeModel.Create();
                schema.Add(typeof(LocalSecret), false).Add(1, "Name").Add(2, "Score").Add(3, "Text");
                var codec = new ProtobufObjectSerializer<ILocalSecret>(schema,
                    new Dictionary<string, Type> { ["secret"] = typeof(LocalSecret) });
                services.AddKeyedSingleton<IObjectSerializer<ILocalSecret>>(config.EnvelopeDICacheKey,
                    new EncryptingObjectSerializer<ILocalSecret>(codec, encryption, 1_048_576));
            }
            if (engine == ContractRepositoryType.FileSystem)
                services.AddFileRepository(config, runtimeTypeAllowlist: new(typeof(LocalSecret)));
            else if (engine == ContractRepositoryType.SegmentCore)
                services.AddSegmentCoreRepository(config, encryptor: encryption, runtimeTypeAllowlist: new(typeof(LocalSecret)));
            else services.AddAtlasCoreRepository(config, encryptor: encryption, runtimeTypeAllowlist: new(typeof(LocalSecret)));
            return services.BuildServiceProvider();
        }

        long revision;
        string location;
        byte[]? before = null;
        await using (var first = Open(initial: true))
        {
            var notes = first.GetRequiredKeyedService<IRepository<ILocalSecret>>("notes");
            var saved = await notes.SaveAsync(new LocalSecret { Name = "one", Text = null, Score = 42 });
            revision = saved.Envelope!.RevisionTimestampUtcMicroseconds;
            location = saved.Envelope.Location!;
            if (engine == ContractRepositoryType.FileSystem) before = await File.ReadAllBytesAsync(location);
            await notes.SaveAsync(new LocalSecret { Name = "two", Text = "protected", Score = 23 });
        }
        await using (var interrupted = Open())
        {
            var change = interrupted.GetRequiredKeyedService<IEncryptionKeyMigration<ILocalSecret>>("notes");
            int checks = 0;
            ValueTask Guard(CancellationToken token) =>
                ++checks == 3 ? throw new UnauthorizedAccessException() : ValueTask.CompletedTask;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await change.MigrateKeysAsync(previous, new(Guard)));
        }
        await using (var resumed = Open())
        {
            var change = resumed.GetRequiredKeyedService<IEncryptionKeyMigration<ILocalSecret>>("notes");
            Assert.AreEqual(new EncryptionRotationResult(2, 1, 1), await change.MigrateKeysAsync(previous));
            previous.Keys.Clear();
            keys.Rotate();
            Assert.AreEqual(new EncryptionRotationResult(2, 2, 0), await change.MigrateKeysAsync());
            keys.Keys.Remove("initial");
            Assert.AreEqual(new EncryptionRotationResult(2, 0, 2), await change.MigrateKeysAsync());
        }
        await using (var verified = Open())
        {
            var notes = verified.GetRequiredKeyedService<IRepository<ILocalSecret>>("notes");
            await notes.InitializeAsync();
            var first = await notes.SearchFirstAsync(row => row.Name == "one");
            Assert.AreEqual(revision, first!.Envelope!.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual(42, first.Score);
            Assert.IsNull(first.Text);
            var second = await notes.SearchFirstAsync(row => row.Name == "two");
            Assert.AreEqual(23, second!.Score);
            Assert.AreEqual("protected", second.Text);
        }

        if (before is null) return;
        previous.Keys[previous.Active] = originalKey;
        await File.WriteAllBytesAsync(location, before);
        await using var replay = Open();
        var migration = replay.GetRequiredKeyedService<IEncryptionKeyMigration<ILocalSecret>>("notes");
        await Assert.ThrowsExactlyAsync<RecordRollbackException>(async () => await migration.MigrateKeysAsync(previous));
    }
}
