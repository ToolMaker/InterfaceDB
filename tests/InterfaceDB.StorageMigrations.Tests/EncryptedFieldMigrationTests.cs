// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.Serialization;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Migrations;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Embedded;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Migrations;

[TestClass]
public sealed class EncryptedFieldMigrationTests
{
    [TestMethod]
    [DataRow("1.0.0")]
    [DataRow("2.0.0")]
    public async Task EncryptedFields_RebindToDestinationProviderKeyAndVersion_WithoutChangingSource(string destinationVersion)
    {
        var scratch = OperatingSystem.IsWindows() ? @"C:\Temp\InterfaceDBStorageMigrationTests\fields" : Path.Combine(Path.GetTempPath(), "InterfaceDBStorageMigrationTests", "fields");
        var root = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = new FieldConfig("source", Path.Combine(root, "file"), "1.0.0");
            var segment = new FieldConfig("destination", Path.Combine(root, "segment"), destinationVersion);
            var story = string.Concat(Enumerable.Repeat("rabbit café 🐇 ", 800));
            var privateStory = story + "confidential";
            long revision;
            var sourceServices = new ServiceCollection();
            sourceServices.AddKeyedSingleton<IEncryptor>("source", new AesGcmEncryptor(new RotatingKeys("old")));
            sourceServices.AddFileRepository<IFieldRecord>(file);
            await using (var source = sourceServices.BuildServiceProvider())
            {
                var stored = await source.GetRequiredService<IEnvelopeMetadataRepository<IFieldRecord>>()
                    .SaveWithExtensionMetadataAsync(new FieldRecord
                    {
                        Secret = "secret-field-value", Number = 79, Story = story, PrivateStory = privateStory
                    }, "original-15", new byte[] { 8 },
                        new EnvelopeWriteCondition(0, ExpectedMissing: true));
                revision = stored.Envelope!.RevisionTimestampUtcMicroseconds;
            }
            var sourcePayload = Directory.GetFiles(file.DataRoot, "*.mpk", SearchOption.AllDirectories).Single();
            var before = await File.ReadAllBytesAsync(sourcePayload);
            var services = new ServiceCollection();
            services.AddKeyedSingleton<IEncryptor>("source", new AesGcmEncryptor(new RotatingKeys("new"),
                new AesGcmEncryptorOptions { RotationMode = EncryptionRotationMode.ReencryptOnRead }));
            services.AddFileRepository<IFieldRecord>(file);
            var destinationEncryptor = new AesGcmEncryptor(new Key(77));
            services.AddSegmentCoreRepository<IFieldRecord>(segment, new() { EnableBackgroundMaintenance = false }, encryptor: destinationEncryptor);
            services.AddStorageMigration<IFieldRecord>("fields", sp => new StorageMigration<IFieldRecord>(new()
                { MigrationId = "fields-to-segment", RunningVersion = destinationVersion },
                StorageMigrationEndpointFactory.FileSource<IFieldRecord>(sp, "source", PlatformFilePublication.Instance),
                StorageMigrationEndpointFactory.LocalDestination<IFieldRecord>(sp, "destination",
                    Path.Combine(segment.DataRoot, ".segment-core", destinationVersion), PlatformFilePublication.Instance, async ct =>
                    {
                        var maintenance = sp.GetRequiredKeyedService<ISegmentCoreRepositoryMaintenance<IFieldRecord>>("destination");
                        await maintenance.CheckpointAsync(ct);
                        if (!(await maintenance.VerifyIntegrityAsync(ct)).IsValid)
                            throw new InvalidDataException("Destination integrity check failed.");
                    }), new FieldUpgrade(),
                new SerializerStorageMigrationFingerprint<IFieldRecord>(sp.GetRequiredKeyedService<BinaryObjectSerializer<IFieldRecord>>("destination"), "binary-v1"),
                new FileStorageMigrationStateStore(Path.Combine(root, "receipt"), "fields", destinationEncryptor, PlatformFilePublication.Instance)));
            await using var provider = services.BuildServiceProvider();
            var repository = provider.GetRequiredService<IRepository<IFieldRecord>>();
            var moved = await repository.QueryFirstAsync(_ => true);
            Assert.IsNotNull(moved);
            Assert.AreEqual("secret-field-value", moved.Secret);
            Assert.AreEqual(79, moved.Number);
            Assert.AreEqual(story, moved.Story);
            Assert.AreEqual(privateStory, moved.PrivateStory);
            Assert.IsTrue(moved.Envelope!.EncryptedFields.ContainsKey(nameof(IFieldRecord.PrivateStory)));
            Assert.IsFalse(moved.Envelope.EncryptedFields.ContainsKey(nameof(IFieldRecord.Story)));
            Assert.AreEqual("original-15", moved.Envelope!.EnvelopeCacheKey);
            Assert.AreEqual(revision, moved.Envelope.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual(destinationVersion, moved.Envelope.VersionTag);
            Assert.IsTrue(moved.Envelope.EncryptedFields.ContainsKey(nameof(IFieldRecord.Secret)));
            CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(sourcePayload));
            moved.Secret = "edited-after-migration";
            await repository.SaveAsync(moved);
            var edited = await repository.QueryFirstAsync(_ => true);
            Assert.AreEqual("edited-after-migration", edited!.Secret);
            Assert.AreEqual(story, edited.Story);
            Assert.AreEqual(privateStory, edited.PrivateStory);
            CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(sourcePayload));
        }
        finally
        {
            var resolved = Path.GetFullPath(root);
            Assert.IsTrue(resolved.StartsWith(Path.GetFullPath(scratch) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            DeleteOwned(new DirectoryInfo(resolved));
        }
    }

    private static void DeleteOwned(DirectoryInfo directory)
    {
        foreach (var child in directory.EnumerateFileSystemInfos())
            if ((child.Attributes & FileAttributes.ReparsePoint) != 0) child.Delete();
            else if (child is DirectoryInfo nested) DeleteOwned(nested);
            else child.Delete();
        directory.Delete();
    }
    private sealed class Key(int value) : IKeyProvider
    { public ReadOnlyMemory<byte> GetCurrentKey() => Enumerable.Repeat((byte)value, 32).ToArray(); }
    private sealed class RotatingKeys(string active) : IRotatingKeyProvider
    {
        public string GetActiveKeyId() => active;
        public ReadOnlyMemory<byte> GetCurrentKey() => GetKey(active);
        public ReadOnlyMemory<byte> GetKey(string keyId) => Enumerable.Repeat(keyId switch
        { "old" => (byte)41, "new" => (byte)42, _ => throw new InvalidOperationException("Unknown test key.") }, 32).ToArray();
    }
    private sealed class FieldUpgrade : IStorageMigrationTransform<IFieldRecord>
    {
        public string Identity => "fields-compatible-v1-v2";
        public IFieldRecord Transform(IFieldRecord source, string sourceVersion, string destinationVersion) => source;
    }
    // Different IDs ensure a migration really decodes the source and writes with
    // the destination's codec. Blindly carrying either frame forward would fail.
    private sealed class TestCodec(byte codecId) : IStorageCompressor
    {
        private readonly GZipStorageCompressor _gzip = new();
        public byte CodecId => codecId;
        public byte[] Compress(ReadOnlyMemory<byte> input) => _gzip.Compress(input);
        public void Decompress(ReadOnlyMemory<byte> input, Span<byte> destination) => _gzip.Decompress(input, destination);
    }
    private sealed class FieldConfig(string key, string root, string version) : IDbContractConfigDto<IFieldRecord>
    {
        public string EnvelopeDICacheKey => key;
        public string ContractName => "FieldRecord";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string DataRoot => root;
        public string ActiveVersion => version;
        public ContractRepositoryType RepositoryType => key == "source" ? ContractRepositoryType.FileSystem : ContractRepositoryType.SegmentCore;
        public StorageObjectCardinality ObjectCardinality => StorageObjectCardinality.Multiple;
        public StoragePolicy? StoragePolicy => InterfaceDB.Engine.Storage.StoragePolicy.Default with
        {
            HydrateOnInitialize = false, WatchStorageChanges = false,
            StringCompression = new() { Compressor = new TestCodec(key == "source" ? (byte)5 : (byte)6) }
        };
    }
}

[StorageScope(VersionTag = "1.0.0")]
public interface IFieldRecord : IStoredContract<IFieldRecord>
{
    [EncryptedStorageField] string? Secret { get; set; }
    [EncryptedStorageField] int Number { get; set; }
    [CompressedStorageField] string? Story { get; set; }
    [CompressedStorageField, EncryptedStorageField] string? PrivateStory { get; set; }
}

public sealed class FieldRecord : IFieldRecord
{
    public string? Secret { get; set; }
    public int Number { get; set; }
    public string? Story { get; set; }
    public string? PrivateStory { get; set; }
    [IgnoreDataMember] public IObjectEnvelope<IFieldRecord>? Envelope { get; private set; }
}
