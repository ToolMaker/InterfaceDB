// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using InterfaceDB.Serialization.Protobuf;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Serialization.Protobuf;

[TestClass]
public sealed partial class StringFieldTests
{
    [TestMethod]
    [DataRow(ContractRepositoryType.FileSystem, false, StorageObjectCacheMode.WeakObject)]
    [DataRow(ContractRepositoryType.FileSystem, true, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(ContractRepositoryType.SegmentCore, false, StorageObjectCacheMode.StrongObject)]
    [DataRow(ContractRepositoryType.SegmentCore, true, StorageObjectCacheMode.WeakObject)]
    [DataRow(ContractRepositoryType.AtlasCore, false, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(ContractRepositoryType.AtlasCore, true, StorageObjectCacheMode.StrongObject)]
    [DataRow(ContractRepositoryType.Memory, false, StorageObjectCacheMode.MetadataOnly)]
    [DataRow(ContractRepositoryType.Memory, true, StorageObjectCacheMode.StrongObject)]
    public async Task LazyAccessAndEdits(ContractRepositoryType engine, bool protobuf, StorageObjectCacheMode cache)
    {
        var scratch = OperatingSystem.IsWindows() ? @"C:\Temp\InterfaceDB-StringFields" : Path.Combine(Path.GetTempPath(), "InterfaceDB-StringFields");
        var root = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
        var config = new Config(root, engine, new() { ObjectCacheMode = cache, WatchStorageChanges = false });
        var keys = new Keys();
        var codec = new CountingCompressor();
        var body = string.Concat(Enumerable.Repeat(" \t界 \0🐇 é story in the forest\r\n", 1024));
        ServiceProvider Open()
        {
            var services = new ServiceCollection();
            var encryption = new AesGcmEncryptor(keys);
            IBoundedRevisionObjectSerializer<IStory> serializer = protobuf ?
                new ProtobufSchema<IStory>().Map<Story>("story", (1, "Title"), (2, "Body"), (3, "Private")).Build()
                : new BinaryObjectSerializer<IStory>();
            services.AddKeyedSingleton<IStorageCompressor>("story", codec);
            services.AddKeyedSingleton<IObjectSerializer<IStory>>("story", new EncryptingObjectSerializer<IStory>(serializer, encryption));
            services.AddKeyedSingleton<IEncryptor>("story", encryption);
            switch (engine)
            {
                case ContractRepositoryType.FileSystem: services.AddFileRepository(config); break;
                case ContractRepositoryType.SegmentCore: services.AddSegmentCoreRepository(config); break;
                case ContractRepositoryType.AtlasCore: services.AddAtlasCoreRepository(config); break;
                case ContractRepositoryType.Memory: services.AddMemoryRepository(config); break;
                default: throw new ArgumentOutOfRangeException(nameof(engine));
            }
            return services.BuildServiceProvider();
        }

        try
        {
            await using var connection = Open();
            var db = connection.GetRequiredKeyedService<IRepository<IStory>>("story");
            await db.InitializeAsync();
            var original = await db.SaveAsync(new Story { Title = "first", Body = body, Private = body });
            Assert.AreEqual(2, codec.Packs);
            Assert.AreEqual(1, original.Envelope!.EncryptedFields.Count);
            var cipher = original.Envelope.EncryptedFields["Private"].Ciphertext.ToArray();
            Assert.IsLessThan(body.Length / 4, cipher.Length);
            if (engine != ContractRepositoryType.Memory) await connection.DisposeAsync();

            IStory later;
            await using (var next = engine == ContractRepositoryType.Memory ? null : Open())
            {
                if (next is not null) db = next.GetRequiredKeyedService<IRepository<IStory>>("story");
                await db.InitializeAsync();
                var read = await db.QuerySingleAsync(x => x.Title == "first");
                var stale = await db.QuerySingleAsync(x => x.Title == "first");
                read.Title = "changed";
                // Neither unsaved edits nor caller-visible buffers can alter the committed row.
                read.Envelope!.EncryptedFields["Private"].Ciphertext[^1] ^= 1;
                var changed = await db.SaveAsync(read);
                CollectionAssert.AreEqual(cipher, changed.Envelope!.EncryptedFields["Private"].Ciphertext);
                Assert.AreEqual(2, codec.Packs);
                Assert.AreEqual(0, codec.Expansions, "Title-only read and write opened a string.");
                var opened = changed.Private;
                Assert.AreEqual(body, opened);
                Assert.AreSame(opened, changed.Private);
                Assert.AreEqual(1, codec.Expansions);
                var plain = changed.Body;
                Assert.AreEqual(body, plain);
                Assert.AreSame(plain, changed.Body);
                Assert.AreEqual(2, codec.Expansions);
                stale.Body = "discard";
                await Assert.ThrowsExactlyAsync<WriteConflictException<IStory>>(() => db.SaveAsync(stale).AsTask());
                keys.Active = "new";
                changed.Title = "rotated";
                var rotated = await db.SaveAsync(changed);
                Assert.IsFalse(cipher.SequenceEqual(rotated.Envelope!.EncryptedFields["Private"].Ciphertext));
                var concrete = await db.QueryAsync<Story>(x => x.Title == "rotated");
                Assert.IsNotNull(concrete);
                Assert.AreEqual(body, concrete.Body);
                Assert.AreEqual(body, concrete.Private);
                rotated.Private = null;
                rotated.Body = " ";
                var blank = await db.SaveAsync(rotated);
                Assert.IsNull(blank.Private);
                Assert.AreEqual(" ", blank.Body);
                blank.Private = "";
                blank.Body = null;
                await db.SaveAsync(blank);
                var last = await db.QuerySingleAsync(x => x.Title == "rotated");
                Assert.IsNull(last.Body);
                Assert.AreEqual("", last.Private);
                last.Body = body;
                last.Private = body;
                await db.SaveAsync(last);
                later = await db.QuerySingleAsync(x => x.Title == "rotated");
            }
            await connection.DisposeAsync();
            Assert.AreEqual(body, later.Body);
            Assert.AreEqual(body, later.Private);
        }
        finally
        {
            if (Directory.Exists(root)) DeleteOwned(new(root), Path.GetFullPath(scratch) + Path.DirectorySeparatorChar);
        }
    }

    [TestMethod]
    [DataRow(ContractRepositoryType.SegmentCore, false)]
    [DataRow(ContractRepositoryType.AtlasCore, true)]
    public async Task ProtectedIndexRestoresWithoutOpeningBodiesAndRebuildsAfterDamage(ContractRepositoryType engine, bool protobuf)
    {
        var scratch = OperatingSystem.IsWindows() ? @"C:\Temp\InterfaceDB-StringFields" : Path.Combine(Path.GetTempPath(), "InterfaceDB-StringFields");
        var root = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
        var config = new VaultConfig(root, engine);
        var keys = new Keys();
        var codec = new CountingCompressor();
        var unique = string.Concat(Enumerable.Repeat("SecretPineForest", 200));
        ServiceProvider Open()
        {
            var services = new ServiceCollection();
            var encryption = new AesGcmEncryptor(keys);
            IBoundedRevisionObjectSerializer<IVault> serializer = protobuf ?
                new ProtobufSchema<IVault>().Map<Vault>("vault", (1, "Title"), (2, "Body")).Build()
                : new BinaryObjectSerializer<IVault>();
            services.AddKeyedSingleton<IStorageCompressor>("vault", codec);
            services.AddKeyedSingleton<IObjectSerializer<IVault>>("vault", new EncryptingObjectSerializer<IVault>(serializer, encryption));
            if (engine == ContractRepositoryType.SegmentCore) services.AddSegmentCoreRepository(config, encryptor: encryption);
            else services.AddAtlasCoreRepository(config, encryptor: encryption);
            return services.BuildServiceProvider();
        }
        try
        {
            await using (var provider = Open())
            {
                var db = provider.GetRequiredKeyedService<IRepository<IVault>>("vault");
                await db.InitializeAsync();
                await db.SaveManyAsync(Enumerable.Range(0, 100).Select(i => new Vault
                    { Title = "catalog-marker-" + i, Body = unique + i }));
            }

            var path = Directory.GetFiles(root, "catalog-protected-*.idbsidx", SearchOption.AllDirectories).Single();
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.IsTrue(bytes.AsSpan().StartsWith("IDBE"u8));
            Assert.AreEqual(-1, bytes.AsSpan().IndexOf("catalog-marker"u8));
            Assert.AreEqual(-1, bytes.AsSpan().IndexOf("SecretPineForest"u8));
            var before = codec.Expansions;
            await using (var provider = Open())
            {
                var db = provider.GetRequiredKeyedService<IRepository<IVault>>("vault");
                await db.InitializeAsync();
                Assert.AreEqual(before, codec.Expansions, "The checkpoint was not reused.");
                var stories = await db.QueryManyAsync(x => x.Title.StartsWith("catalog-marker-", StringComparison.Ordinal)).ToListAsync();
                Assert.AreEqual(100, stories.Count);
                Assert.AreEqual(before, codec.Expansions, "Selecting titles opened the bodies.");
                var body = stories[0].Body;
                Assert.AreSame(body, stories[0].Body);
                Assert.AreEqual(before + 1, codec.Expansions);
                var match = unique + 5;
                Assert.AreEqual("catalog-marker-5", (await db.QuerySingleAsync(x => x.Body == match)).Title);
            }
            bytes[^1] ^= 1;
            await File.WriteAllBytesAsync(path, bytes);
            before = codec.Expansions;
            await using (var provider = Open())
            {
                var db = provider.GetRequiredKeyedService<IRepository<IVault>>("vault");
                await db.InitializeAsync();
                Assert.AreEqual(before + 100, codec.Expansions);
                var match = unique + 55;
                Assert.AreEqual("catalog-marker-55", (await db.QuerySingleAsync(x => x.Body == match)).Title);
            }
            var restored = await File.ReadAllBytesAsync(path);
            Assert.IsFalse(bytes.SequenceEqual(restored));
        }
        finally
        {
            if (Directory.Exists(root)) DeleteOwned(new(root), Path.GetFullPath(scratch) + Path.DirectorySeparatorChar);
        }
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface IVault : IStoredContract<IVault>
    {
        [SearchIndex] string Title { get; set; }
#pragma warning disable IDB008 // This test explicitly checks encrypted catalog persistence.
        [CompressedStorageField, EncryptedStorageField(AllowSearchIndex = true, CacheDecryptedString = true)]
        [SearchIndex(SearchIndexMode.Exact)] string Body { get; set; }
#pragma warning restore IDB008
    }
    public sealed class Vault : IVault
    {
        public string Title { get; set; } = "";
        public string Body { get; set; } = "";
        public IObjectEnvelope<IVault>? Envelope { get; private set; }
    }
    private sealed record VaultConfig(string DataRoot, ContractRepositoryType RepositoryType) : IDbContractConfigDto<IVault>
    {
        public string EnvelopeDICacheKey => "vault";
        public string ContractName => "Vault";
        public string FileExtension => ".bin";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? ActiveVersion => "1.0.0";
        public StoragePolicy StoragePolicy => new() { ObjectCacheMode = StorageObjectCacheMode.MetadataOnly,
            UsePersistentSearchIndexCatalog = true,
            SearchIndexStartup = InterfaceDB.Engine.Indexes.IndexStartupStrategy.ValidateAndRepair, WatchStorageChanges = false };
    }

    private static void DeleteOwned(DirectoryInfo directory, string prefix)
    {
        Assert.IsTrue(directory.FullName.StartsWith(prefix, StringComparison.Ordinal));
        Assert.IsFalse(directory.Attributes.HasFlag(FileAttributes.ReparsePoint));
        foreach (var entry in directory.EnumerateFileSystemInfos())
            if (entry is DirectoryInfo child) DeleteOwned(child, prefix);
            else entry.Delete();
        directory.Delete();
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface IStory : IStoredContract<IStory>
    {
        [SearchIndex] string Title { get; set; }
        [CompressedStorageField] string? Body { get; set; }
        [CompressedStorageField, EncryptedStorageField(CacheDecryptedString = true)] string? Private { get; set; }
    }

    public sealed class Story : IStory
    {
        public string Title { get; set; } = "";
        public string? Body { get; set; }
        public string? Private { get; set; }
        public IObjectEnvelope<IStory>? Envelope { get; private set; }
    }

    private sealed class CountingCompressor : IStorageCompressor
    {
        private readonly GZipStorageCompressor _gzip = new();
        public int Packs, Expansions;
        public byte CodecId => _gzip.CodecId;
        public byte[] Compress(ReadOnlyMemory<byte> input)
        {
            Interlocked.Increment(ref Packs);
            return _gzip.Compress(input);
        }
        public void Decompress(ReadOnlyMemory<byte> input, Span<byte> destination)
        {
            Interlocked.Increment(ref Expansions);
            _gzip.Decompress(input, destination);
        }
    }

    private sealed class Keys : IRotatingKeyProvider
    {
        private readonly byte[] _old = RandomNumberGenerator.GetBytes(32), _new = RandomNumberGenerator.GetBytes(32);
        internal string Active = "old";
        internal bool DenyAccess;
        public string GetActiveKeyId() => Active;
        public ReadOnlyMemory<byte> GetCurrentKey() => GetKey(Active);
        public ReadOnlyMemory<byte> GetKey(string id) => DenyAccess ? throw new CryptographicException("Test key unavailable.") : id switch
        { "old" => _old, "new" => _new, _ => throw new CryptographicException() };
    }

    private sealed record Config(string DataRoot, ContractRepositoryType RepositoryType, StoragePolicy StoragePolicy)
        : IDbContractConfigDto<IStory>
    {
        public string EnvelopeDICacheKey => "story";
        public string ContractName => "Story";
        public string FileExtension => ".bin";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? ActiveVersion => "1.0.0";
    }
}
