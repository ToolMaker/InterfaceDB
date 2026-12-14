using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Migrations;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Encryption;
using Idb.Libraries.Implementation.Maintenance;
using Idb.Libraries.Implementation.Serialization;
using Idb.Storage.SegmentCore;
using MessagePack;
using MessagePack.Resolvers;

namespace Idb.Storage.AtlasCore.Tests;

[TestClass]
public sealed class LegacyStoreMigrationTests
{
    public interface IEntry : IStoredContract<IEntry> { string Text { get; set; } }
    public sealed class Entry : IEntry
    {
        public string Text { get; set; } = "";
        public IObjectEnvelope<IEntry>? Envelope => null;
    }

    public sealed class Unregistered : IEntry
    {
        internal static int Constructions;
        public Unregistered() => Interlocked.Increment(ref Constructions);
        public string Text { get; set; } = "not public";
        public IObjectEnvelope<IEntry>? Envelope => null;
    }

    [TestMethod]
    public async Task InventoryNeverConstructsUnenrolledLegacyImplementations()
    {
        using var root = new HybridPartitionTests.Temp();
        var config = new Config<IEntry>(Path.Combine(root.Path, "db"), ContractRepositoryType.FileSystem);
        var work = Directory.CreateDirectory(Path.Combine(root.Path, "work")).FullName;
        var tool = new LegacyStoreMigration<IEntry>(config, new LegacyFileStoreAdapter(), new(typeof(Entry)), work);
        await Assert.ThrowsAsync<IOException>(() => tool.InventoryAsync());
        Assert.IsFalse(Directory.Exists(config.DataRoot));
        var dir = Directory.CreateDirectory(Path.Combine(config.DataRoot, "1.0.0")).FullName;
        var row = Payload("secret-key", 0);
        row.ImplementationTypeName = typeof(Unregistered).AssemblyQualifiedName;
        row.ObjectInstance = new Unregistered();
        var options = MessagePackSerializerOptions.Standard.WithResolver(TypelessContractlessStandardResolver.Instance);
        var bytes = MessagePackSerializer.Serialize<IObjectEnvelope<IEntry>>(row, options);
        Unregistered.Constructions = 0;
        File.WriteAllBytes(Path.Combine(dir, "secret-key.mpk"), bytes);
        var plan = await tool.InventoryAsync();
        Assert.AreEqual(LegacyRecordStatus.UnapprovedImplementation, plan.Records.Single().Status);
        Assert.IsFalse(JsonSerializer.Serialize(plan).Contains("secret-key", StringComparison.Ordinal));
        var dest = Path.Combine(root.Path, "output");
        await Assert.ThrowsAsync<InvalidDataException>(() => tool.ConvertAsync(dest, plan.InventorySha256));
        Assert.IsFalse(Directory.Exists(dest));
        Assert.AreEqual(0, Unregistered.Constructions);
        Assert.IsFalse(Directory.EnumerateFileSystemEntries(work).Any());
    }

    private sealed class EnrollmentCallback(IRecordRollbackAnchor inner, Action afterCommit) : IRecordRollbackAnchor
    {
        public void ValidateStorageRoot(string path) => inner.ValidateStorageRoot(path);
        public void Verify(RecordFingerprint current) => inner.Verify(current);
        public void Commit(IReadOnlyList<RecordFingerprintChange> changes)
        {
            inner.Commit(changes);
            afterCommit();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LateEnrollmentChangeIsNeverPublishedOrClaimedAsOwned(bool foreign)
    {
        using var root = new HybridPartitionTests.Temp();
        var config = new Config<IEntry>(Path.Combine(root.Path, "db"), ContractRepositoryType.FileSystem);
        var work = Directory.CreateDirectory(Path.Combine(root.Path, "work")).FullName;
        var dir = Directory.CreateDirectory(Path.Combine(config.DataRoot, "1.0.0")).FullName;
        File.WriteAllBytes(Path.Combine(dir, "a.mpk"), Typeless("a"));
        var original = Digests(config.DataRoot);
        var tool = new LegacyStoreMigration<IEntry>(config, new LegacyFileStoreAdapter(), new(typeof(Entry)), work);
        var plan = await tool.InventoryAsync();
        Assert.IsTrue(plan.CanConvert);
        var dest = Path.Combine(root.Path, "output");
        string? changed = null;
        var witness = new EnrollmentCallback(FileRecordRollbackAnchor.Create(Path.Combine(root.Path, "heads")), () =>
        {
            var stage = Directory.EnumerateDirectories(root.Path, ".output.offline-*").Single();
            changed = Path.Combine(stage, "store", "1.0.0", foreign ? "unowned" : "a.mpk");
            var bytes = foreign ? new byte[1] : File.ReadAllBytes(changed);
            bytes[^1] ^= 1;
            File.WriteAllBytes(changed, bytes);
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => tool.ConvertAsync(dest, plan.InventorySha256, witness));
        Assert.IsNotNull(changed);
        Assert.IsFalse(Directory.Exists(dest));
        if (foreign) CollectionAssert.AreEqual(new byte[] { 1 }, File.ReadAllBytes(changed));
        else Assert.IsFalse(File.Exists(changed));
        CollectionAssert.AreEqual(original, Digests(config.DataRoot));
        Assert.IsFalse(Directory.EnumerateFileSystemEntries(work).Any());
    }

    private sealed class InterruptedAdapter(bool damage) : ILegacyStoreAdapter
    {
        private readonly LegacyFileStoreAdapter _files = new();
        public ContractRepositoryType RepositoryType => _files.RepositoryType;
        public string ContextProvider => _files.ContextProvider;
        public string? ProviderDirectory => null;
        public int Writes;
        public ValueTask<ILegacyRecordSource> OpenSourceAsync(string directory, CancellationToken token) =>
            _files.OpenSourceAsync(directory, token);

        public async ValueTask<ILegacyRecordDestination> CreateDestinationAsync(string directory, CancellationToken token) =>
            new Writer(this, await _files.CreateDestinationAsync(directory, token), damage);

        private sealed class Writer(InterruptedAdapter owner, ILegacyRecordDestination writer, bool corrupt) : ILegacyRecordDestination
        {
            public ValueTask AddAsync(string key, byte[] payload, CancellationToken token)
            {
                if (++owner.Writes == 2)
                {
                    if (!corrupt) throw new IOException("Injected write failure.");
                    payload[^1] ^= 1;
                }
                return writer.AddAsync(key, payload, token);
            }

            public ValueTask DisposeAsync() => writer.DisposeAsync();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MidConversionFailureNeverPublishesAPartialStore(bool damage)
    {
        using var root = new HybridPartitionTests.Temp();
        var config = new Config<IEntry>(Path.Combine(root.Path, "db"), ContractRepositoryType.FileSystem);
        var work = Directory.CreateDirectory(Path.Combine(root.Path, "work")).FullName;
        var dir = Directory.CreateDirectory(Path.Combine(config.DataRoot, "1.0.0")).FullName;
        foreach (var key in new[] { "a", "b" }) File.WriteAllBytes(Path.Combine(dir, key + ".mpk"), Typeless(key));
        var original = Digests(config.DataRoot);
        var limited = new LegacyStoreMigration<IEntry>(config, new LegacyFileStoreAdapter(), new(typeof(Entry)),
            work, limits: new() { MaximumSnapshotBytes = 1 });
        await Assert.ThrowsAsync<InvalidDataException>(() => limited.InventoryAsync());
        var adapter = new InterruptedAdapter(damage);
        var tool = new LegacyStoreMigration<IEntry>(config, adapter, new(typeof(Entry)), work);
        var plan = await tool.InventoryAsync();
        Assert.IsTrue(plan.CanConvert);
        var dest = Path.Combine(root.Path, "output");
        if (damage) await Assert.ThrowsAsync<InvalidDataException>(() => tool.ConvertAsync(dest, plan.InventorySha256));
        else await Assert.ThrowsAsync<IOException>(() => tool.ConvertAsync(dest, plan.InventorySha256));
        Assert.AreEqual(2, adapter.Writes);
        CollectionAssert.AreEqual(original, Digests(config.DataRoot));
        Assert.IsFalse(Directory.Exists(dest));
        Assert.IsFalse(Directory.EnumerateFileSystemEntries(work).Any());
        Assert.IsFalse(Directory.EnumerateDirectories(root.Path, ".output.*").Any());
    }

    public interface ISecret : IStoredContract<ISecret>
    {
        [EncryptedStorageField("account")]
        int? Number { get; set; }
    }

    public sealed class Secret : ISecret
    {
        public int? Number { get; set; }
        public IObjectEnvelope<ISecret>? Envelope => null;
    }

    private sealed record Config<T>(string DataRoot, ContractRepositoryType RepositoryType) : IDbContractConfigDto<T>
        where T : class, IStoredContract<T>
    {
        public string EnvelopeDICacheKey => "offline";
        public string ContractName => "entries";
        public string ActiveVersion => "1.0.0";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public StoragePolicy StoragePolicy { get; init; } = StoragePolicy.Default;
    }

    private sealed class Key : IKeyProvider
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        public ReadOnlyMemory<byte> GetCurrentKey() => _key;
    }

    private sealed class Ring : IRotatingKeyProvider
    {
        private readonly Key _old = new(), _new = new();
        public string Active { get; set; } = "old";
        public string GetActiveKeyId() => Active;
        public ReadOnlyMemory<byte> GetCurrentKey() => GetKey(Active);
        public ReadOnlyMemory<byte> GetKey(string id) => id switch
        {
            "old" => _old.GetCurrentKey(), "new" => _new.GetCurrentKey(), _ => throw new CryptographicException()
        };
    }

    private static FileObjectEnvelope<IEntry> Payload(string key, long revision = 42) => new()
    {
        VersionTag = "1.0.0", EnvelopeCacheKey = key, RevisionTimestampUtcMicroseconds = revision,
        ObjectInstance = new Entry { Text = "private text" }, ImplementationTypeName = typeof(Entry).AssemblyQualifiedName,
        ExtensionMetadata = [2, 3], CacheObjectInstance = true
    };

    private static byte[] Typeless(string key, bool bare = false)
    {
        var options = MessagePackSerializerOptions.Standard.WithResolver(TypelessContractlessStandardResolver.Instance);
        return bare ? MessagePackSerializer.Serialize(Payload(key, 0), options)
            : MessagePackSerializer.Serialize<IObjectEnvelope<IEntry>>(Payload(key, 0), options);
    }

    private static string[] Digests(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .OrderBy(static path => path, StringComparer.Ordinal)
        .Select(file => $"{file} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))}").ToArray();

    private static string DirectoryFor(string root, ILegacyStoreAdapter adapter)
        => Path.Combine(root, adapter.ProviderDirectory ?? "", "1.0.0");

    [TestMethod]
    [DataRow(ContractRepositoryType.FileSystem)]
    [DataRow(ContractRepositoryType.SegmentCore)]
    [DataRow(ContractRepositoryType.AtlasCore)]
    public async Task LegacyAndCurrentRecordsAreInventoriedConvertedAndReopened(ContractRepositoryType type)
    {
        using var root = new HybridPartitionTests.Temp();
        ILegacyStoreAdapter adapter = type switch
        {
            ContractRepositoryType.FileSystem => new LegacyFileStoreAdapter(),
            ContractRepositoryType.SegmentCore => new LegacySegmentCoreStoreAdapter(),
            _ => new LegacyAtlasCoreStoreAdapter()
        };
        var config = new Config<IEntry>(Path.Combine(root.Path, "source"), type);
        var dest = Path.Combine(root.Path, "output");
        var work = Directory.CreateDirectory(Path.Combine(root.Path, "tmp")).FullName;
        var source = Directory.CreateDirectory(DirectoryFor(config.DataRoot, adapter)).FullName;
        var ring = new Ring();
        var encryptor = new AesGcmEncryptor(ring);
        var types = new StoredRuntimeTypeAllowlist<IEntry>(typeof(Entry));
        var serializer = new BinaryObjectSerializer<IEntry>(runtimeTypeAllowlist: types);
        var current = encryptor.Encrypt(serializer.Serialize(Payload("c")),
            StorageEncryptionContext.Create(config, adapter.ContextProvider, "c"));
        await using (var records = await adapter.CreateDestinationAsync(source, default))
        {
            await records.AddAsync("a", encryptor.Encrypt(Typeless("a")), default);
            await records.AddAsync("b", encryptor.Encrypt(serializer.Serialize(Payload("b"))), default);
            await records.AddAsync("c", current, default);
        }

        var clock = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(clock, 1000);
        BinaryPrimitives.WriteInt64LittleEndian(clock.AsSpan(8), ~1000L);
        File.WriteAllBytes(Path.Combine(adapter.ProviderDirectory is null ? config.DataRoot : source, ".idb-revision-clock"), clock);
        var before = Digests(config.DataRoot);
        ring.Active = "new";
        var migration = new LegacyStoreMigration<IEntry>(config, adapter, types, work, ring);
        var plan = await migration.InventoryAsync();
        Assert.IsTrue(plan.CanConvert, JsonSerializer.Serialize(plan));
        Assert.AreEqual(3, plan.Records.Count);
        Assert.AreEqual(1000L, plan.ClockFloor);
        Assert.IsTrue(plan.Records[0].Typeless);
        Assert.AreEqual(2, plan.Records[0].EncryptionVersion);
        Assert.IsFalse(plan.Records[1].Typeless);
        Assert.AreEqual(LegacyRecordStatus.Current, plan.Records[2].Status);
        Assert.IsFalse(Directory.Exists(dest));
        CollectionAssert.AreEqual(before, Digests(config.DataRoot));
        var witness = FileRecordRollbackAnchor.Create(Path.Combine(root.Path, "anchor"));
        var result = await migration.ConvertAsync(dest, plan.InventorySha256, witness);
        Assert.AreEqual(2, result.Converted);
        Assert.AreEqual(1, result.Unchanged);
        Assert.AreEqual(3, result.Verified);
        CollectionAssert.AreEqual(before, Digests(config.DataRoot));
        Assert.IsFalse(Directory.EnumerateFileSystemEntries(work).Any());
        var version = DirectoryFor(dest, adapter);
        CollectionAssert.AreEqual(clock, File.ReadAllBytes(Path.Combine(adapter.ProviderDirectory is null ? dest : version,
            ".idb-revision-clock")));
        await using var output = await adapter.OpenSourceAsync(version, default);
        foreach (var key in new[] { "a", "b", "c" })
        {
            var bytes = await output.ReadAsync(key, default);
            witness.Verify(RecordFingerprints.Create(config, adapter.ContextProvider, "1.0.0", key, bytes));
            var plain = encryptor.Decrypt(bytes, StorageEncryptionContext.Create(config, adapter.ContextProvider, key));
            Assert.IsTrue(plain.AsSpan().StartsWith("IDB6"u8));
            var row = serializer.Deserialize(plain);
            Assert.AreEqual("private text", row.ObjectInstance!.Text);
            Assert.AreEqual(key == "a" ? 0L : 42L, row.RevisionTimestampUtcMicroseconds);
            CollectionAssert.AreEqual(new byte[] { 2, 3 }, row.ExtensionMetadata);
            Assert.IsTrue(row.CacheObjectInstance);
            if (key == "c") CollectionAssert.AreEqual(current, bytes);
            Assert.Throws<CryptographicException>(() => encryptor.Decrypt(bytes, StorageEncryptionContext.Create(config, adapter.ContextProvider, "different")));
        }
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(980)]
    public async Task V1EnvelopeAndDeclaredFieldAreBothBound(int? value)
    {
        using var root = new HybridPartitionTests.Temp();
        var config = new Config<ISecret>(Path.Combine(root.Path, "db"), ContractRepositoryType.FileSystem);
        var source = Directory.CreateDirectory(Path.Combine(config.DataRoot, "1.0.0")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(root.Path, "scratch")).FullName;
        var type = new StoredRuntimeTypeAllowlist<ISecret>(typeof(Secret));
        var key = new Key();
        var encryptor = new AesGcmEncryptor(key);
        var serializer = new BinaryObjectSerializer<ISecret>(runtimeTypeAllowlist: type);
        var row = new FileObjectEnvelope<ISecret>
        {
            EnvelopeCacheKey = "id", VersionTag = "1.0.0", ObjectInstance = new Secret(),
            EncryptedFields = new Dictionary<string, EncryptedFieldValue>
            {
                ["Number"] = new()
                {
                    ProfileName = "account", PropertyTypeName = typeof(int?).FullName + ", "
                        + typeof(int?).Assembly.GetName().Name + ", Version=1.0.0.0",
                    Ciphertext = encryptor.Encrypt(MessagePackSerializer.Serialize(value))
                }
            }
        };
        File.WriteAllBytes(Path.Combine(source, "id.mpk"), encryptor.Encrypt(serializer.Serialize(row)));
        var migration = new LegacyStoreMigration<ISecret>(config, new LegacyFileStoreAdapter(), type, work, key);
        var plan = await migration.InventoryAsync();
        Assert.IsTrue(plan.CanConvert);
        Assert.AreEqual(1, plan.Records.Single().ContextlessFields);
        Assert.AreEqual(1, plan.Records.Single().EncryptionVersion);
        var dest = Path.Combine(root.Path, "dest");
        await migration.ConvertAsync(dest, plan.InventorySha256);
        var context = StorageEncryptionContext.Create(config, "file", "id");
        var current = serializer.Deserialize(encryptor.Decrypt(
            File.ReadAllBytes(Path.Combine(dest, "1.0.0", "id.mpk")), context));
        var cipher = current.EncryptedFields["Number"].Ciphertext;
        Assert.IsNull(current.ObjectInstance!.Number);
        Assert.AreEqual(value, MessagePackSerializer.Deserialize<int?>(encryptor.Decrypt(cipher,
            StorageEncryptionContext.CreateField(context, "Number"))));
        Assert.Throws<CryptographicException>(() => encryptor.Decrypt(cipher, StorageEncryptionContext.CreateField(context, "Other")));
    }

    [TestMethod]
    public async Task DamagedMixedInputReportsEveryRecordWithoutPublishingOrLoggingSecrets()
    {
        using var root = new HybridPartitionTests.Temp();
        var config = new Config<IEntry>(Path.Combine(root.Path, "db"), ContractRepositoryType.FileSystem);
        var source = Directory.CreateDirectory(Path.Combine(config.DataRoot, "1.0.0")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(root.Path, "scratch")).FullName;
        var key = new Key();
        var types = new StoredRuntimeTypeAllowlist<IEntry>(typeof(Entry));
        var serializer = new BinaryObjectSerializer<IEntry>(runtimeTypeAllowlist: types);
        var wrongKey = new AesGcmEncryptor(new Key());
        File.WriteAllBytes(Path.Combine(source, "private-key.mpk"), Typeless("private-key", bare: true));
        File.WriteAllBytes(Path.Combine(source, "identity.mpk"), serializer.Serialize(Payload("different")));
        File.WriteAllBytes(Path.Combine(source, "bad.mpk"), [0x82, 0xC1]);
        File.WriteAllBytes(Path.Combine(source, "trailing.mpk"), [.. serializer.Serialize(Payload("trailing")), 1]);
        File.WriteAllBytes(Path.Combine(source, "encrypted.mpk"), wrongKey.Encrypt(serializer.Serialize(Payload("encrypted"))));
        var converter = new LegacyStoreMigration<IEntry>(config, new LegacyFileStoreAdapter(), types, work, key,
            allowPlaintextInput: true);
        var inventory = await converter.InventoryAsync();
        Assert.IsFalse(inventory.CanConvert);
        Assert.AreEqual(5, inventory.Records.Count);
        Assert.AreEqual(1, inventory.Records.Count(row => row.Accepted), JsonSerializer.Serialize(inventory));
        Assert.AreEqual(LegacyRecordStatus.AuthenticationFailed, inventory.Records[1].Status);
        Assert.AreEqual(LegacyRecordStatus.WrongIdentity, inventory.Records[2].Status);
        Assert.IsFalse(JsonSerializer.Serialize(inventory).Contains("private", StringComparison.OrdinalIgnoreCase));
        var dest = Path.Combine(root.Path, "destination");
        await Assert.ThrowsAsync<InvalidDataException>(() => converter.ConvertAsync(dest, inventory.InventorySha256));
        Assert.IsFalse(Directory.Exists(dest));
        Assert.IsFalse(Directory.EnumerateFileSystemEntries(work).Any());
    }

    [TestMethod]
    public async Task InventoryBindsTheExactSourceAndNeverOverwritesAnExistingDestination()
    {
        using var root = new HybridPartitionTests.Temp();
        var config = new Config<IEntry>(Path.Combine(root.Path, "db"), ContractRepositoryType.FileSystem);
        var dir = Directory.CreateDirectory(Path.Combine(config.DataRoot, "1.0.0")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(root.Path, "scratch")).FullName;
        var types = new StoredRuntimeTypeAllowlist<IEntry>(typeof(Entry));
        var converter = new LegacyStoreMigration<IEntry>(config, new LegacyFileStoreAdapter(), types, work);
        var file = Path.Combine(dir, "legacy.mpk");
        File.WriteAllBytes(file, Typeless("legacy"));
        var plan = await converter.InventoryAsync();
        Assert.IsTrue(plan.CanConvert, JsonSerializer.Serialize(plan));
        var dest = Path.Combine(root.Path, "new");
        File.WriteAllBytes(Path.Combine(dir, "new.mpk"), Typeless("new"));
        await Assert.ThrowsAsync<InvalidDataException>(() => converter.ConvertAsync(dest, plan.InventorySha256));
        Assert.IsFalse(Directory.Exists(dest));
        var current = await converter.InventoryAsync();
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            converter.ConvertAsync(dest, current.InventorySha256, cancellationToken: stopped.Token));
        Assert.IsFalse(Directory.Exists(dest));
        Assert.AreEqual(2, (await converter.ConvertAsync(dest, current.InventorySha256)).Converted);
        var before = Digests(dest);
        await Assert.ThrowsAsync<IOException>(() => converter.ConvertAsync(dest, current.InventorySha256));
        CollectionAssert.AreEqual(before, Digests(dest));
        await Assert.ThrowsAsync<ArgumentException>(() => converter.ConvertAsync(config.DataRoot, current.InventorySha256));
        Assert.IsFalse(Directory.EnumerateFileSystemEntries(work).Any());
    }
}
