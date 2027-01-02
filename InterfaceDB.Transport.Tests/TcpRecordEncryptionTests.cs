// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using InterfaceDB.Serialization.Protobuf;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private sealed class SecretRecordRules : ITcpRecordWritePolicy<IScopedSecret>
    {
        public bool PrepareSave(DataAccessContext context, string recordId, IScopedSecret? current, IScopedSecret candidate)
        {
            if (current is null) candidate.Secret = "host-only secret";
            return candidate.Secret == "host-only secret";
        }
        public bool AllowDelete(DataAccessContext context, string recordId, IScopedSecret current) => false;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RecordAccess_EncryptedFieldsStayOnServerAndUpdatesUseTheActiveScopedKey(bool protobuf)
    {
        var format = protobuf ? ProtobufObjectSerializer<IScopedSecret>.EnvelopeFormat : TcpRepositoryOptions<IScopedSecret>.EnvelopeFormat;
        var manifest = Manifest() with { EnvelopeFormat = format };
        var contract = new TestNoteConfig<IScopedSecret>();
        var fields = new TcpRecordFields<IScopedSecret>("secret-v1", () => new ScopedSecret())
            .Editable(p => p.Label).Editable(p => p.Number);
        IRevisionObjectSerializer<IScopedSecret> codec = protobuf
            ? new ProtobufSchema<IScopedSecret>()
            .Map<ScopedSecret>("secret",
                (1, nameof(ScopedSecret.Label)),
                (2, nameof(ScopedSecret.Secret)),
                (3, nameof(ScopedSecret.Number)))
            .Build()
            : new BinaryObjectSerializer<IScopedSecret>(runtimeTypeAllowlist: new(typeof(ScopedSecret)));
        var keys = new TestScopeKeys();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var registration = new TcpStoreRegistration("people", manifest, store)
            .WithRecordAccess(contract, codec, fields, new SecretRecordRules(), keys);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { DefaultAccessPolicy = null, Stores = [registration] });
        var options = new TcpRepositoryOptions<IScopedSecret>
        {
            Connection = Options(host, Token("alice")).Connection with { Manifest = manifest },
            Contract = contract, RuntimeTypes = new(typeof(ScopedSecret)), SerializerEnvelopeFormat = format
        }.WithRecordAccess(fields);
        await using var client = new TcpRepository<IScopedSecret>(options);
        var item = await client.SaveAsync(new ScopedSecret { Label = "approved-label", Secret = "forged", Number = 10 });
        var id = item.Envelope!.EnvelopeCacheKey;
        Assert.IsNull(item.Secret);
        Assert.AreEqual(10, item.Number);
        Assert.AreEqual(0, item.Envelope.EncryptedFields.Count);
        var partition = DataAccessScope.Partitioned(Issuer, "alice");
        var scope = new ScopedEncodedStore(store, partition);
        var bytes = (await scope.GetAsync(id))!;
        Assert.IsFalse(Encoding.UTF8.GetString(bytes).Contains("approved-label"));
        Assert.IsFalse(Encoding.UTF8.GetString(bytes).Contains("host-only secret"));
        var persisted = keys.Lookups.First();
        Assert.AreEqual(partition.Identity, persisted.Partition);
        var lookups = keys.Lookups.Count;
        keys.Rotate();
        var read = await client.QuerySingleAsync(_ => true);
        Assert.IsTrue(keys.Lookups.Count > lookups, "A new lease must resolve the current partition keys.");
        Assert.IsNull(read.Secret);
        Assert.AreEqual(10, read.Number);
        read.Number = 22;
        read.Secret = "untrusted";
        var updated = await client.SaveAsync(read);
        keys.Keys.Remove("initial");
        Assert.AreEqual(22, (await client.QuerySingleAsync(_ => true)).Number);
        var trusted = new TcpRecordStorage<IScopedSecret>("people", contract,
            new EncryptingObjectSerializer<IScopedSecret>(codec, persisted.CreateEncryptor(keys), 1024 * 1024), 1024 * 1024);
        var opened = trusted.Read(id, (await scope.GetAsync(id))!, updated.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.AreEqual("host-only secret", opened.Secret);
        Assert.AreEqual(22, opened.Number);
        Assert.AreEqual(2, opened.Envelope!.EncryptedFields.Count);
        await using var wire = await TcpEncodedEnvelopeStore.ConnectAsync(options.Connection);
        var view = (await wire.GetAsync(id))!;
        Assert.AreEqual(updated.Envelope.RevisionTimestampUtcMicroseconds, TcpRecordProtocol.Reference(id, view).Revision);
        CollectionAssert.AreEqual(fields.EncodeView(updated), view[TcpRecordProtocol.HeaderBytes..]);
    }

    private sealed class FamilyRecordRules : ITcpRecordWritePolicy<IFamilyNote>
    {
        public bool PrepareSave(DataAccessContext context, string recordId, IFamilyNote? current, IFamilyNote candidate)
            => context.Identity?.SecurityIdentity is not null && !string.IsNullOrWhiteSpace(candidate.Name);
        public bool AllowDelete(DataAccessContext context, string recordId, IFamilyNote current) => false;
    }

    [TestMethod]
    public async Task RecordAccess_AuthenticatedFamilyDeterminesBothDataAndKeyAccess()
    {
        var fields = new TcpRecordFields<IFamilyNote>("family-v1", () => new FamilyNote()).Editable(p => p.Name);
        var keys = new TestKeyDirectory();
        var contract = new TestNoteConfig<IFamilyNote>();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var registration = new TcpStoreRegistration("people", Manifest(), store).WithRecordAccess(contract,
            new BinaryObjectSerializer<IFamilyNote>(runtimeTypeAllowlist: new(typeof(FamilyNote))),
            fields, new FamilyRecordRules(), keys);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, AuthenticationProvider = new DirectoryAuthentication(),
            TokenValidator = null, Stores = [registration], AuthorizeIdentity = (identity, _, _) => identity.SecurityIdentity is not null
        });
        TcpRepository<IFamilyNote> Open(string user) => new(new TcpRepositoryOptions<IFamilyNote>
        {
            Contract = contract, RuntimeTypes = new(typeof(FamilyNote)),
            Connection = Options(host, "unused").Connection with
            {
                TokenProvider = null, AuthenticationMode = TcpStoreAuthenticationMode.Provider,
                CredentialsProvider = new DirectoryLogin(user)
            }
        }.WithRecordAccess(fields));
        await using var alice = Open("alice");
        await using var bob = Open("bob");
        await using var carol = Open("carol");
        var created = await alice.SaveAsync(new FamilyNote { Name = "family" });
        var read = await bob.QuerySingleAsync(_ => true);
        Assert.AreEqual("family", read.Name);
        Assert.AreEqual(1, keys.Rings.Count);
        read.Name = "updated";
        await bob.SaveAsync(read);
        Assert.AreEqual("updated", (await alice.QuerySingleAsync(_ => true)).Name);
        Assert.IsNull(await carol.QueryFirstByStorageKeyAsync(created.Envelope!.EnvelopeCacheKey));
        Assert.IsNull(await carol.QueryFirstAsync(_ => true));
        Assert.AreEqual(2, keys.Rings.Count);
    }

    [TestMethod]
    public async Task RecordAccess_RejectsMissingPoliciesUnsafeEncryptionAndImportGrants()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var profile = ProfileRegistration(store);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await TcpStoreHost.StartAsync(HostOptions(store) with
            { DefaultAccessPolicy = null, Stores = [profile] }));
        var sensitive = new TcpStoreRegistration("people", Manifest(), store).WithRecordAccess(new TestNoteConfig<IScopedSecret>(),
            new BinaryObjectSerializer<IScopedSecret>(runtimeTypeAllowlist: new(typeof(ScopedSecret))),
            new TcpRecordFields<IScopedSecret>("private", () => new ScopedSecret()).Editable(p => p.Label), new SecretRecordRules());
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await TcpStoreHost.StartAsync(HostOptions(store) with
            { Stores = [sensitive] }));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await TcpStoreHost.StartAsync(HostOptions(store) with
            { Stores = [profile with { RevisionImportPolicy = new PermitExternalRevisions() }] }));
        await using var host = await RecordHost(store);
        Assert.ThrowsExactly<ArgumentException>(() => new TcpRepository<IRemotePerson>(
            Profiles(host) with { Encryptor = new AesGcmEncryptor(new SerializerKey()) }));
    }

    private sealed class PermitExternalRevisions : IRepositoryRevisionImportPolicy
    {
        public bool AuthorizeImport(DataAccessContext context, DataAccessScope authorizedScope, long sourceRevision) => true;
    }
}
