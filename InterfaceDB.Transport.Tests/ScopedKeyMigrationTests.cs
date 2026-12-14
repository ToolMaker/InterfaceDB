using System.Security.Cryptography;
using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Encryption;
using Idb.Libraries.Implementation.Serialization;
using Idb.Serialization.Protobuf;
using Idb.Transport;
using Idb.Transport.Repositories;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Meta;

namespace InterfaceDB.Transport.Tests;

public sealed partial class TcpRepositoryTests
{
    [StorageAccess(StorageAccessMode.Membership, "Family")]
    [StorageScope(VersionTag = "1.0.0")]
    public interface IFamilyNote : IStoredContract<IFamilyNote> { string Name { get; set; } }
    [StorageAccess(StorageAccessMode.Shared)]
    [StorageScope(VersionTag = "1.0.0")]
    public interface ISharedNote : IStoredContract<ISharedNote> { string Name { get; set; } }

    [MessagePackObject(keyAsPropertyName: true, AllowPrivate = true)]
    public sealed class FamilyNote : IFamilyNote
    {
        public string Name { get; set; } = "";
        [IgnoreMember] public IObjectEnvelope<IFamilyNote>? Envelope { get; private set; }
    }

    [MessagePackObject(keyAsPropertyName: true, AllowPrivate = true)]
    public sealed class SharedNote : ISharedNote
    {
        public string Name { get; set; } = "";
        [IgnoreMember] public IObjectEnvelope<ISharedNote>? Envelope { get; private set; }
    }

    private sealed class TestKeyDirectory : IRepositoryKeyResolver
    {
        internal readonly Dictionary<string, TestScopeKeys> Rings = [];
        public ValueTask<IRotatingKeyProvider> ResolveAsync(RepositoryKeyScope scope, CancellationToken token = default)
        {
            if (!Rings.TryGetValue(scope.ScopeId, out var ring)) Rings[scope.ScopeId] = ring = new();
            return ring.ResolveAsync(scope, token);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ScopedKeys_ShareOnlyTheKeyRingApprovedByTheIdentityProvider(bool family)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var registration = family ? TcpStoreRegistration.ForContract<IFamilyNote>("people", Manifest(), store)
            : TcpStoreRegistration.ForContract<ISharedNote>("people", Manifest(), store);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, AuthenticationProvider = new DirectoryAuthentication(),
            TokenValidator = null, Stores = [registration], AuthorizeIdentity = (identity, _, _) => identity.SecurityIdentity is not null
        });
        var keys = new TestKeyDirectory();
        if (family) await Verify<IFamilyNote>(new FamilyNote { Name = "family" });
        else await Verify<ISharedNote>(new SharedNote { Name = "catalogue" });
        async Task Verify<T>(T value) where T : class, IStoredContract<T>
        {
            TcpRepositoryOptions<T> For(string login) => new()
            {
                Contract = new TestNoteConfig<T>(), RuntimeTypes = new(value.GetType()), ScopedKeys = keys,
                Connection = Options(host, "unused").Connection with
                {
                    TokenProvider = null, AuthenticationMode = TcpStoreAuthenticationMode.Provider,
                    CredentialsProvider = new DirectoryLogin(login)
                }
            };
            await using var a = new TcpRepository<T>(For("alice"));
            await using var b = new TcpRepository<T>(For("bob"));
            await using var c = new TcpRepository<T>(For("carol"));
            await a.SaveAsync(value);
            Assert.IsNotNull(await b.QueryFirstAsync(_ => true));
            Assert.AreEqual(1, keys.Rings.Count);
            var ring = keys.Rings.Values.Single();
            Assert.AreEqual(family ? StorageAccessMode.Membership : StorageAccessMode.Shared, ring.Lookups[0].Mode);
            ring.Rotate();
            Assert.AreEqual(new EncryptionRotationResult(1, 1, 0), await b.MigrateKeysAsync());
            ring.Keys.Remove("initial");
            Assert.IsNotNull(await a.QueryFirstAsync(_ => true));
            Assert.AreEqual(!family, await c.QueryFirstAsync(_ => true) is not null);
            Assert.AreEqual(family ? 2 : 1, keys.Rings.Count);
        }
    }

    [TestMethod]
    public async Task ScopedKeys_ProvisionedRingsStaySeparateAcrossAliasesAccountsAndVersionUpgrades()
    {
        var alice = DataAccessScope.Partitioned(Issuer, "alice");
        var bob = DataAccessScope.Partitioned(Issuer, "bob");
        var manifest = Manifest();
        RepositoryKeyScope For(string store, DataAccessScope scope) =>
            RepositoryKeyScope.ForApprovedPartition<IPrivateNote>(store, manifest, scope);
        var first = For("people", alice);
        var second = For("people", bob);
        var other = For("other", alice);
        var keys = new TestScopeKeys();
        var others = new TestScopeKeys();
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => For("people", DataAccessScope.Unrestricted));
        Assert.ThrowsExactly<ArgumentException>(() => new RepositoryKeyRingResolver([(first, keys), (first, others)]));
        Assert.ThrowsExactly<ArgumentException>(() => new RepositoryKeyRingResolver([(first, keys), (second, keys)]));
        var resolver = new RepositoryKeyRingResolver([(first, keys), (other, others)]);
        var next = RepositoryKeyScope.ForApprovedPartition<IPrivateNote>("people",
            manifest with { ContractVersion = "2.0.0", ContractSchemaHash = "notes-v2" }, alice);
        Assert.AreSame(keys, await resolver.ResolveAsync(next));
        Assert.AreSame(others, await resolver.ResolveAsync(other));
        await Assert.ThrowsAsync<CryptographicException>(async () => await resolver.ResolveAsync(second));
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            DefaultAccessPolicy = null, Stores = [TcpStoreRegistration.ForContract<IPrivateNote>("people", manifest, store)]
        });
        await using var mine = new TcpRepository<IPrivateNote>(NoteOptions(host, "alice") with { ScopedKeys = resolver });
        await mine.SaveAsync(new PrivateNote { Name = "private" });
        var approved = await ((IApprovedRepositoryEncryption<IPrivateNote>)mine).GetEncryptionAsync();
        Assert.AreSame(approved, await ((IApprovedRepositoryEncryption<IPrivateNote>)mine).GetEncryptionAsync());
        await using var denied = new TcpRepository<IPrivateNote>(NoteOptions(host, "bob") with { ScopedKeys = resolver });
        await Assert.ThrowsAsync<CryptographicException>(async () => await denied.InitializeAsync());
        Assert.AreEqual("private", (await mine.QuerySingleAsync(_ => true)).Name);
    }

    [TestMethod]
    public async Task ScopedKeys_KeyedDiSharesTheSameBindingAndDeclinesUnavailableKeys()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            DefaultAccessPolicy = null, Stores = [TcpStoreRegistration.ForContract<IPrivateNote>("people", Manifest(), store)]
        });
        var keys = new TestScopeKeys();
        var services = new ServiceCollection();
        services.AddTcpRepository(NoteOptions(host, "alice") with { ScopedKeys = keys }, "notes");
        await using var provider = services.BuildServiceProvider();
        var db = provider.GetRequiredKeyedService<TcpRepository<IPrivateNote>>("notes");
        var maintenance = provider.GetRequiredKeyedService<IEncryptionKeyMigration<IPrivateNote>>("notes");
        Assert.AreSame(db, maintenance);
        Assert.AreEqual(0, keys.Lookups.Count);
        var material = keys.Keys[keys.Active];
        keys.Keys.Clear();
        await Assert.ThrowsAsync<CryptographicException>(async () => await db.SaveAsync(new PrivateNote { Name = "unavailable" }));
        keys.Keys[keys.Active] = material;
        Assert.AreEqual(new EncryptionRotationResult(0, 0, 0), await maintenance.MigrateKeysAsync());
        await db.SaveAsync(new PrivateNote { Name = "available" });
        Assert.AreEqual(new EncryptionRotationResult(1, 0, 1), await maintenance.MigrateKeysAsync());
        Assert.AreEqual(2, keys.Lookups.Count);
    }

    [TestMethod]
    public async Task ScopedKeys_RejectConflictingOptionsOrUnapprovedScopeBeforeResolvingKeys()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await Host(store);
        var keys = new TestScopeKeys();
        var options = NoteOptions(host, "alice") with { ScopedKeys = keys };
        Assert.ThrowsExactly<InvalidOperationException>(() => new TcpRepository<IRemotePerson>(
            Options(host, Token("alice")) with { ScopedKeys = keys }));
        Assert.ThrowsExactly<ArgumentException>(() => new TcpRepository<IPrivateNote>(
            options with { Encryptor = new AesGcmEncryptor(keys) }));
        Assert.ThrowsExactly<ArgumentException>(() => new TcpRepository<IPrivateNote>(options with
        {
            StoragePolicy = options.StoragePolicy with { EncryptedFieldWrites = EncryptedFieldWriteMode.LegacyContextless }
        }));
        await using var repository = new TcpRepository<IPrivateNote>(options);
        await Assert.ThrowsAsync<RemoteStoreException>(async () => await repository.InitializeAsync());
        Assert.AreEqual(0, keys.Lookups.Count);
    }

    [TestMethod]
    public async Task ScopedKeys_DifferentUsersSamePhysicalKeyAndEvenSameAesMaterialRejectSwaps()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            DefaultAccessPolicy = null, Stores = [TcpStoreRegistration.ForContract<IPrivateNote>("people", Manifest(), store)]
        });
        var keys = new TestScopeKeys();
        var a = NoteOptions(host, "alice") with { ScopedKeys = keys };
        var b = NoteOptions(host, "bob") with { ScopedKeys = keys };
        await using var alice = new TcpRepository<IPrivateNote>(a);
        await using var bob = new TcpRepository<IPrivateNote>(b);
        var create = new EnvelopeWriteCondition(0, ExpectedMissing: true);
        await alice.SaveWithExtensionMetadataAsync(new PrivateNote { Name = "Alice note" }, "same", null, create);
        await bob.SaveWithExtensionMetadataAsync(new PrivateNote { Name = "Bob note" }, "same", null, create);
        Assert.AreEqual("Alice note", (await alice.QuerySingleAsync(_ => true)).Name);
        Assert.AreEqual("Bob note", (await bob.QuerySingleAsync(_ => true)).Name);
        Assert.AreEqual(2, keys.Lookups.Count);
        Assert.AreNotEqual(keys.Lookups[0].ScopeId, keys.Lookups[1].ScopeId);
        Assert.AreEqual(DataAccessScope.Partitioned(Issuer, "alice").Identity, keys.Lookups[0].Partition);
        byte[] encoded;
        await using (var raw = await TcpEncodedEnvelopeStore.ConnectAsync(a.Connection))
            encoded = (await raw.GetAsync("same"))!;
        Assert.IsTrue(encoded.AsSpan().StartsWith("IDBE"u8));
        Assert.AreEqual(3, encoded[4]);
        Assert.IsFalse(encoded.AsSpan().IndexOf("Alice note"u8) >= 0);
        await using (var raw = await TcpEncodedEnvelopeStore.ConnectAsync(b.Connection))
            await raw.PutAsync("same", encoded);
        await Assert.ThrowsAsync<CryptographicException>(async () => await bob.QueryFirstAsync(_ => true));
        await Assert.ThrowsAsync<CryptographicException>(async () => await bob.MigrateKeysAsync(keys));
        Assert.AreEqual("Alice note", (await alice.QuerySingleAsync(_ => true)).Name);
    }

    [StorageAccess(StorageAccessMode.User)]
    [StorageScope(VersionTag = "1.0.0")]
    public interface IScopedSecret : IStoredContract<IScopedSecret>
    {
        string Label { get; set; }
        [EncryptedStorageField] string? Secret { get; set; }
        [EncryptedStorageField] int Number { get; set; }
    }

    private sealed class InterruptOneCommit(IEncodedEnvelopeStore store) : IEncodedEnvelopeStore
    {
        internal bool InterruptNext { get; set; }
        internal int Writes { get; private set; }
        public EncodedStoreCapabilities Capabilities => store.Capabilities;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken cancellationToken = default)
        {
            var reply = await store.ExecuteAsync(request, cancellationToken);
            if (request.IsMutation)
            {
                Writes++;
                if (InterruptNext)
                {
                    InterruptNext = false;
                    throw new IOException("Test interruption after a committed record.");
                }
            }
            return reply;
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ScopedKeys_MigrationNeverEnablesPlaintextOrContextlessImports(bool contextless)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            DefaultAccessPolicy = null, Stores = [TcpStoreRegistration.ForContract<IPrivateNote>("people", Manifest(), store)]
        });
        var source = NoteOptions(host, "alice");
        await using (var original = new TcpRepository<IPrivateNote>(source))
            await original.SaveWithExtensionMetadataAsync(new PrivateNote { Name = "record" }, "one", null,
                new EnvelopeWriteCondition(0, ExpectedMissing: true));
        var keys = new TestScopeKeys();
        byte[] input;
        await using (var raw = await TcpEncodedEnvelopeStore.ConnectAsync(source.Connection))
        {
            input = (await raw.GetAsync("one"))!;
            if (contextless)
            {
                input = new AesGcmEncryptor(keys).Encrypt(input);
                await raw.PutAsync("one", input);
            }
        }
        await using var scoped = new TcpRepository<IPrivateNote>(source with { ScopedKeys = keys });
        await Assert.ThrowsAsync<CryptographicException>(async () => await scoped.MigrateKeysAsync(keys));
        await Assert.ThrowsAsync<CryptographicException>(async () => await scoped.InitializeAsync());
        await using var after = await TcpEncodedEnvelopeStore.ConnectAsync(source.Connection);
        CollectionAssert.AreEqual(input, await after.GetAsync("one"));
    }

    [TestMethod]
    public async Task ScopedKeys_InterruptedUpgradeReconcilesCommittedRecordsOnExplicitRerun()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var interrupt = new InterruptOneCommit(storage);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(interrupt) with
        {
            DefaultAccessPolicy = null, Stores = [TcpStoreRegistration.ForContract<IPrivateNote>("people", Manifest(), interrupt)]
        });
        var source = new TestScopeKeys();
        var options = NoteOptions(host, "alice");
        await using (var original = new TcpRepository<IPrivateNote>(options with { Encryptor = new AesGcmEncryptor(source) }))
            await original.SaveManyAsync([new PrivateNote { Name = "one" }, new PrivateNote { Name = "two" }, new PrivateNote { Name = "three" }]);
        var before = interrupt.Writes;
        var target = options with { ScopedKeys = new TestScopeKeys() };
        await using (var interrupted = new TcpRepository<IPrivateNote>(target))
        {
            interrupt.InterruptNext = true;
            await Assert.ThrowsExactlyAsync<RemoteCommitOutcomeUnknownException>(async () => await interrupted.MigrateKeysAsync(source));
            Assert.AreEqual(before + 1, interrupt.Writes, "An uncertain commit must never trigger an automatic retry.");
        }
        await using var resumed = new TcpRepository<IPrivateNote>(target);
        await Assert.ThrowsAsync<CryptographicException>(async () => await resumed.InitializeAsync());
        Assert.AreEqual(new EncryptionRotationResult(3, 2, 1), await resumed.MigrateKeysAsync(source));
        Assert.AreEqual(before + 3, interrupt.Writes);
        source.Keys.Clear();
        var results = new List<string>();
        await foreach (var note in resumed.QueryManyAsync(_ => true)) results.Add(note.Name);
        CollectionAssert.AreEquivalent(new[] { "one", "two", "three" }, results);
        Assert.AreEqual(new EncryptionRotationResult(3, 0, 3), await resumed.MigrateKeysAsync());
        Assert.AreEqual(before + 3, interrupt.Writes);
    }

    [TestMethod]
    [DataRow("sign-out")]
    [DataRow("account-switch")]
    [DataRow("cancel")]
    [DataRow("key-id")]
    [DataRow("material")]
    public async Task ScopedKeys_ChangesDuringMaintenanceStopBeforeTheNextCommit(string interruption)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var commits = new InterruptOneCommit(storage);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(commits) with
        {
            DefaultAccessPolicy = null, Stores = [TcpStoreRegistration.ForContract<IPrivateNote>("people", Manifest(), commits)]
        });
        var login = new SwitchingTokenProvider(Token("alice"));
        var originalOptions = NoteOptions(host, "alice");
        var options = originalOptions with { Connection = originalOptions.Connection with { TokenProvider = login } };
        var source = new TestScopeKeys();
        await using (var original = new TcpRepository<IPrivateNote>(options with { Encryptor = new AesGcmEncryptor(source) }))
            await original.SaveManyAsync([new PrivateNote { Name = "one" }, new PrivateNote { Name = "two" }]);
        var before = commits.Writes;
        var target = new TestScopeKeys();
        var material = target.Keys[target.Active];
        using var cancel = new CancellationTokenSource();
        ValueTask Check(CancellationToken token)
        {
            if (commits.Writes == before) return ValueTask.CompletedTask;
            switch (interruption)
            {
                case "sign-out": throw new UnauthorizedAccessException();
                case "account-switch": login.Token = Token("bob"); break;
                case "cancel": cancel.Cancel(); break;
                case "key-id": target.Rotate(); break;
                case "material": target.Keys[target.Active] = RandomNumberGenerator.GetBytes(32); break;
            }
            return ValueTask.CompletedTask;
        }
        await using var db = new TcpRepository<IPrivateNote>(options with { ScopedKeys = target });
        async Task Run() => await db.MigrateKeysAsync(source, new(Check), cancel.Token);
        if (interruption == "sign-out") await Assert.ThrowsAsync<UnauthorizedAccessException>(Run);
        else if (interruption == "account-switch") await Assert.ThrowsAsync<InvalidOperationException>(Run);
        else if (interruption == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(Run);
        else await Assert.ThrowsAsync<CryptographicException>(Run);
        Assert.AreEqual(before + 1, commits.Writes);
        login.Token = Token("alice");
        target.Active = "initial";
        target.Keys["initial"] = material;
        Assert.AreEqual(new EncryptionRotationResult(2, 1, 1), await db.MigrateKeysAsync(source));
        Assert.AreEqual(before + 2, commits.Writes);
        Assert.AreEqual(new EncryptionRotationResult(2, 0, 2), await db.MigrateKeysAsync());
    }

    private sealed class UnavailableResolver : IRepositoryKeyResolver
    {
        public ValueTask<IRotatingKeyProvider> ResolveAsync(RepositoryKeyScope scope, CancellationToken cancellationToken = default)
            => throw new IOException("Private key vault failure detail");
    }

    [TestMethod]
    public async Task ScopedKeys_ResolverFailureDoesNotExposeSecretsOrSignalDatabaseDowntime()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            DefaultAccessPolicy = null, Stores = [TcpStoreRegistration.ForContract<IPrivateNote>("people", Manifest(), store)]
        });
        await using var db = new TcpRepository<IPrivateNote>(NoteOptions(host, "alice") with { ScopedKeys = new UnavailableResolver() });
        var error = await Assert.ThrowsAsync<CryptographicException>(async () => await db.MigrateKeysAsync());
        Assert.IsNull(error.InnerException);
        Assert.IsFalse(error.ToString().Contains("Private key vault failure detail", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ScopedKeys_CorruptLastRecordOrInsufficientBudgetFailsBeforeWritingAnything()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var observed = new InterruptOneCommit(storage);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(observed) with
        {
            DefaultAccessPolicy = null, Stores = [TcpStoreRegistration.ForContract<IPrivateNote>("people", Manifest(), observed)]
        });
        var options = NoteOptions(host, "alice");
        var previous = new SerializerKey();
        await using (var seed = new TcpRepository<IPrivateNote>(options with { Encryptor = new AesGcmEncryptor(previous) }))
        {
            foreach (var key in new[] { "a", "z" })
                await seed.SaveWithExtensionMetadataAsync(new PrivateNote { Name = key }, key, null, new EnvelopeWriteCondition(0, ExpectedMissing: true));
        }
        int total;
        byte[] last;
        await using (var raw = await TcpEncodedEnvelopeStore.ConnectAsync(options.Connection))
        {
            last = (await raw.GetAsync("z"))!;
            total = 16 + last.Length + (await raw.GetAsync("a"))!.Length;
        }
        var before = observed.Writes;
        var target = options with { ScopedKeys = new TestScopeKeys() };
        await using (var limited = new TcpRepository<IPrivateNote>(target with { MaximumSnapshotBytes = total }))
            await Assert.ThrowsAsync<InvalidDataException>(async () => await limited.MigrateKeysAsync(previous));
        await using (var readOnly = new TcpRepository<IPrivateNote>(target with
        {
            Connection = target.Connection with { RequiredCapabilities = EncodedStoreCapabilities.Read
                | EncodedStoreCapabilities.Enumerate | EncodedStoreCapabilities.DurableCommits }
        }))
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await readOnly.MigrateKeysAsync(previous));
        Assert.AreEqual(before, observed.Writes);
        last[^1] ^= 1;
        await using (var raw = await TcpEncodedEnvelopeStore.ConnectAsync(options.Connection))
            await raw.PutAsync("z", last);
        await using var change = new TcpRepository<IPrivateNote>(target);
        await Assert.ThrowsAsync<CryptographicException>(async () => await change.MigrateKeysAsync(previous));
        Assert.AreEqual(before + 1, observed.Writes);
    }

    [MessagePackObject(keyAsPropertyName: true, AllowPrivate = true)]
    public sealed class ScopedSecret : IScopedSecret
    {
        public string Label { get; set; } = "";
        public string? Secret { get; set; }
        public int Number { get; set; }
        [IgnoreMember] public IObjectEnvelope<IScopedSecret>? Envelope { get; private set; }
    }

    private sealed class TestNoteConfig<T> : IDbContractConfigDto<T> where T : class, IStoredContract<T>
    {
        public string EnvelopeDICacheKey => "secret";
        public string ContractName => typeof(T).Name;
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? DataRoot => null;
        public string? ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => ContractRepositoryType.Remote;
        public StoragePolicy? StoragePolicy => null;
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task ScopedKeys_MigrateEnvelopeAndFieldsThenRemoveOldKeysWithoutRevisionChanges(bool protobuf, bool named)
    {
        var format = protobuf ? ProtobufObjectSerializer<IScopedSecret>.EnvelopeFormat : TcpRepositoryOptions<IScopedSecret>.EnvelopeFormat;
        var manifest = Manifest() with { EnvelopeFormat = format };
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            DefaultAccessPolicy = null, Stores = [TcpStoreRegistration.ForContract<IScopedSecret>("people", manifest, store)]
        });
        var connection = Options(host, Token("alice")).Connection with { Manifest = manifest };
        var schema = RuntimeTypeModel.Create();
        schema.Add(typeof(ScopedSecret), false).Add(1, "Label").Add(2, "Secret").Add(3, "Number");
        IRevisionObjectSerializer<IScopedSecret>? codec = protobuf
            ? new ProtobufObjectSerializer<IScopedSecret>(schema, new Dictionary<string, Type> { ["secret"] = typeof(ScopedSecret) }) : null;
        IKeyProvider previous = named ? new TestScopeKeys() : new SerializerKey();
        var old = new AesGcmEncryptor(previous);
        var target = new TestScopeKeys();
        var options = new TcpRepositoryOptions<IScopedSecret>
        {
            Connection = connection, Contract = new TestNoteConfig<IScopedSecret>(), RuntimeTypes = new(typeof(ScopedSecret)),
            ScopedKeys = target, Serializer = codec, SerializerEnvelopeFormat = format
        };
        long rev;
        await using (var legacy = new TcpRepository<IScopedSecret>(options with
        {
            ScopedKeys = null, Encryptor = old,
            Serializer = codec is null ? null : new EncryptingObjectSerializer<IScopedSecret>(codec, old, 1024 * 1024)
        }))
        {
            var saved = await legacy.SaveWithExtensionMetadataAsync(new ScopedSecret
                { Label = "one", Secret = "sensitive", Number = 83 }, "a-6", [1, 2, 3], new EnvelopeWriteCondition(0, ExpectedMissing: true));
            rev = saved.Envelope!.RevisionTimestampUtcMicroseconds;
            await legacy.SaveWithExtensionMetadataAsync(new ScopedSecret { Label = "two", Secret = null, Number = 0 }, "b", null,
                new EnvelopeWriteCondition(0, ExpectedMissing: true));
        }
        async Task<byte[]> Clock()
        {
            await using var raw = await TcpEncodedEnvelopeStore.ConnectAsync(connection);
            return (await raw.GetAsync(".idb-remote-repository-clock-v1"))!;
        }
        var clock = await Clock();
        await using (var upgrade = new TcpRepository<IScopedSecret>(options))
        {
            await Assert.ThrowsAsync<CryptographicException>(async () => await upgrade.InitializeAsync());
            await Assert.ThrowsAsync<CryptographicException>(async () => await upgrade.MigrateKeysAsync(new TestScopeKeys()));
            Assert.AreEqual(new EncryptionRotationResult(2, 2, 0), await upgrade.MigrateKeysAsync(previous));
            Assert.AreEqual(new EncryptionRotationResult(2, 0, 2), await upgrade.MigrateKeysAsync());
            target.Rotate();
            Assert.AreEqual(new EncryptionRotationResult(2, 2, 0), await upgrade.MigrateKeysAsync());
        }
        target.Keys.Remove("initial");
        await using var reopened = new TcpRepository<IScopedSecret>(options);
        var first = await reopened.QueryFirstByStorageKeyAsync("a-6");
        Assert.IsNotNull(first);
        Assert.AreEqual("sensitive", first.Secret);
        Assert.AreEqual("one", first.Label);
        Assert.AreEqual(83, first.Number);
        Assert.AreEqual(rev, first.Envelope!.RevisionTimestampUtcMicroseconds);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, first.Envelope.ExtensionMetadata);
        var second = await reopened.QueryFirstByStorageKeyAsync("b");
        Assert.IsNotNull(second);
        Assert.IsNull(second.Secret);
        Assert.AreEqual(0, second.Number);
        CollectionAssert.AreEqual(clock, await Clock());
        Assert.AreEqual(new EncryptionRotationResult(2, 0, 2), await reopened.MigrateKeysAsync());
    }
}
