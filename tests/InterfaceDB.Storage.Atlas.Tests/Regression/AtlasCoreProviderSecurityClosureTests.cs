// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts.Migrations;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Embedded;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization.MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Storage.Atlas;

public sealed partial class AtlasCoreProviderTests
{
    [TestMethod]
    public async Task ProviderNativeMigration_ReadsContextBoundEncryptedSource()
    {
        using var root = new ProviderTemporaryDirectory();
        var options = ProviderOptions();
        var sourceConfig = new ProviderConfig(root.Path, activeVersion: "1.0.0");
        var sourceRoot = Path.Combine(root.Path, options.DirectoryName, "1.0.0");
        const string key = "encrypted-migration-0";
        var encryptor = new AesGcmEncryptor(new AtlasFixedKeyProvider());
        var serializer = new BinaryObjectSerializer<IAtlasProviderRecord>();
        var envelope = new FileObjectEnvelope<IAtlasProviderRecord>(sourceConfig)
        {
            EnvelopeCacheKey = key,
            RevisionTimestampUtcMicroseconds = 128,
            VersionTag = "1.0.0",
            Location = key,
            ObjectInstance = new AtlasProviderRecordMigration
            {
                Id = "encrypted-migration",
                Name = "Encrypted source",
                Score = 9
            }
        };
        var sourcePayload = ((IContextualEncryptor)encryptor).Encrypt(
            serializer.Serialize(envelope),
            StorageEncryptionContext.Create(sourceConfig, "atlas-core", key));

        await using (var sourceStore = await AtlasCoreStore.OpenAsync(sourceRoot, options.StoreOptions))
        {
            await sourceStore.SaveAsync(key, sourcePayload);
            _ = await sourceStore.CheckpointAsync();
        }

        var targetConfig = new ProviderConfig(root.Path, activeVersion: "2.0.0");
        var services = new ServiceCollection();
        services.AddSingleton<IMigration, AtlasProviderRecordMigration>();
        services.AddAtlasCoreRepository<IAtlasProviderRecord>(
            targetConfig,
            options,
            targetConfig.StoragePolicy,
            new ProviderIdentityFactory(),
            encryptor);
        await using var provider = services.BuildServiceProvider();
        var maintenance = provider.GetRequiredService<IAtlasCoreRepositoryMaintenance<IAtlasProviderRecord>>();

        var result = await maintenance.MigrateFromAsync(sourceRoot, "1.0.0");

        Assert.AreEqual(1, result.Migrated);
        Assert.IsEmpty(result.Failures);
        var repository = provider.GetRequiredService<IEnvelopeRepository<IAtlasProviderRecord>>();
        var migrated = (await repository.GetPhysicalAsync(key))?.ObjectInstance;
        Assert.IsNotNull(migrated);
        Assert.AreEqual("Encrypted source migrated", migrated.Name);
        Assert.AreEqual(109, migrated.Score);
    }

    [TestMethod]
    public async Task Repository_ReadWithHistoricalKey_RewritesRecordWithActiveContextualKey()
    {
        using var root = new ProviderTemporaryDirectory();
        var policy = StoragePolicy.Default with
        {
            HydrateOnInitialize = false,
            RaiseNotifications = false,
            ObjectCacheMode = StorageObjectCacheMode.MetadataOnly
        };
        var config = new ProviderConfig(root.Path, policy);
        var options = ProviderOptions();
        var storeRoot = Path.Combine(root.Path, options.DirectoryName, "1.0.0");
        const string key = "historical-key-0";
        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["old"] = Enumerable.Repeat((byte)0x21, 32).ToArray(),
            ["active"] = Enumerable.Repeat((byte)0x42, 32).ToArray()
        };
        var context = StorageEncryptionContext.Create(config, "atlas-core", key);
        var serializer = new BinaryObjectSerializer<IAtlasProviderRecord>();
        var envelope = new FileObjectEnvelope<IAtlasProviderRecord>(config)
        {
            EnvelopeCacheKey = key,
            RevisionTimestampUtcMicroseconds = 128,
            VersionTag = "1.0.0",
            Location = key,
            ObjectInstance = new AtlasProviderRecord
            {
                Id = "historical-key",
                Name = "Rotate me",
                Score = 17
            }
        };
        var oldEncryptor = new AesGcmEncryptor(new AtlasRotatingTestKeyProvider("old", keys));
        var oldPayload = ((IContextualEncryptor)oldEncryptor).Encrypt(serializer.Serialize(envelope), context);
        await using (var sourceStore = await AtlasCoreStore.OpenAsync(storeRoot, options.StoreOptions))
        {
            await sourceStore.SaveAsync(key, oldPayload);
            _ = await sourceStore.CheckpointAsync();
        }

        var activeEncryptor = new AesGcmEncryptor(
            new AtlasRotatingTestKeyProvider("active", keys),
            new() { RotationMode = EncryptionRotationMode.ReencryptOnRead });
        var services = new ServiceCollection();
        services.AddAtlasCoreRepository<IAtlasProviderRecord>(
            config,
            options,
            config.StoragePolicy,
            new ProviderIdentityFactory(),
            activeEncryptor);
        await using (var provider = services.BuildServiceProvider())
        {
            var repository = provider.GetRequiredService<IEnvelopeRepository<IAtlasProviderRecord>>();
            var read = await repository.GetPhysicalAsync(key);
            Assert.IsNotNull(read);
            Assert.AreEqual("Rotate me", read.ObjectInstance!.Name);
        }

        await using var reopenedStore = await AtlasCoreStore.OpenAsync(storeRoot, options.StoreOptions);
        var rotatedPayload = await reopenedStore.GetAsync(key);
        Assert.IsNotNull(rotatedPayload);
        Assert.AreEqual((byte)0x03, rotatedPayload[4]);
        var metadata = activeEncryptor.DecryptWithMetadata(rotatedPayload, context);
        Assert.AreEqual("active", metadata.KeyId);
        Assert.IsTrue(metadata.UsesCurrentEncryption);
        Assert.IsFalse(metadata.RequiresReencryption);
    }

    [TestMethod]
    public async Task Repository_ConfiguredPayloadLimitRejectsOversizedWriteAndRemainsUsable()
    {
        using var root = new ProviderTemporaryDirectory();
        var policy = StoragePolicy.Default with
        {
            MaximumStoredObjectBytes = 512,
            HydrateOnInitialize = false,
            RaiseNotifications = false
        };
        var config = new ProviderConfig(root.Path, policy);
        await using var provider = BuildProvider(config, ProviderOptions());
        var repository = provider.GetRequiredService<IEnvelopeRepository<IAtlasProviderRecord>>();

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => repository.WriteAsync(new AtlasProviderRecord
        {
            Id = "too-large",
            Name = new string('x', 4_096),
            Score = 1
        }).AsTask());

        var saved = await repository.WriteAsync(new AtlasProviderRecord
        {
            Id = "small",
            Name = "Small",
            Score = 2
        });
        Assert.AreEqual("Small", saved.Name);
    }

    private sealed class AtlasFixedKeyProvider : IKeyProvider
    {
        private readonly byte[] _key = Enumerable.Range(1, 32).Select(static value => (byte)value).ToArray();

        public ReadOnlyMemory<byte> GetCurrentKey() => _key;
    }

    private sealed class AtlasRotatingTestKeyProvider(
        string activeKeyId,
        IReadOnlyDictionary<string, byte[]> keys) : IRotatingKeyProvider
    {
        public ReadOnlyMemory<byte> GetCurrentKey() => GetKey(activeKeyId);

        public string GetActiveKeyId() => activeKeyId;

        public ReadOnlyMemory<byte> GetKey(string keyId) => keys.TryGetValue(keyId, out var key)
            ? key
            : throw new KeyNotFoundException(keyId);
    }
}
