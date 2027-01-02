// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private sealed class IdentitySigningKeys(byte[] key) : IKeyProvider
    {
        public ReadOnlyMemory<byte> GetCurrentKey() => key;
    }

    private sealed class ProofCounter(ITcpRecordProofs inner) : ITcpRecordProofs
    {
        public int Signed { get; private set; }
        public void Write(string id, long revision, Span<byte> destination)
        {
            Signed++;
            inner.Write(id, revision, destination);
        }
        public void Verify(EncodedMutation edit) => inner.Verify(edit);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ServerSearch_ProjectedSignsOnlyReturnedMatchesOnEachPage(bool reuse)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using (var host = await RecordHost(store))
        await using (var client = new TcpRepository<IRemotePerson>(Profiles(host)))
        {
            await Seed(client, "first", 0);
            await Seed(client, "second", 0);
            await Seed(client, "excluded", 0);
        }
        var registration = ProfileRegistration(store).WithServerSearch(new() { ReuseStableProjectedIndexes = reuse });
        var scope = DataAccessScope.Partitioned(Issuer, "parent-a");
        var limits = new TransportLimits();
        await using var source = new RepositoryRevisionStore(new ScopedEncodedStore(store, scope), TimeProvider.System, limits);
        var proofs = new ProofCounter(new TcpRecordProofs(RandomNumberGenerator.GetBytes(32), "people",
            registration.Manifest, scope, new(Issuer, "parent-a")));
        var records = registration.RecordEndpoint!.Open(source, scope, limits, proofs);
        using var engine = registration.Search!.Create(registration, new SubjectDataAccessPolicy());
        var search = engine.Open(source, records, scope, limits);
        var translate = new TcpQueryTranslator<IRemotePerson>();
        var query = translate.Translate(p => p.Name == "absent", false, new(100, 65_536, 2048), null);
        var request = new EncodedStoreRequest { Command = EncodedStoreCommand.Search, PageSize = 1, Payload = query };
        var none = await search.ReadAsync(request, default);
        Assert.AreEqual(0, none.Records!.Length);
        Assert.AreEqual(0, proofs.Signed);
        query = translate.Translate(p => p.Score == 42, false, new(100, 65_536, 2048), null);
        var page = await search.ReadAsync(request with { Payload = query }, default);
        for (var count = 1; count <= 3; count++)
        {
            var hit = page.Records!.Single();
            var revision = TcpRecordProtocol.Reference(hit.Key, hit.Payload).Revision;
            proofs.Verify(new(hit.Key, null) { ExpectedRevision = revision, IdentityProof = TcpRecordProtocol.ReadProof(hit.Payload) });
            Assert.AreEqual(count, proofs.Signed);
            if (count == 3) break;
            Assert.IsNotNull(page.NextAfterKey);
            page = await search.ReadAsync(request with { Payload = null, AfterKey = page.NextAfterKey }, default);
        }
        Assert.IsNull(page.NextAfterKey);
    }

    [TestMethod]
    public async Task RecordIdentity_OriginalAndCanonicalShareNoWritableIdentityAndNewProofsSurviveReconnect()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await RecordHost(store);
        var original = new RemotePerson { Name = "insert" };
        IRemotePerson canonical;
        await using (var client = new TcpRepository<IRemotePerson>(Profiles(host)))
            canonical = await client.SaveAsync(original);
        IEnvelopeIdentity identity = canonical.Envelope!;
        Assert.AreSame(canonical.Envelope, identity);
        Assert.AreEqual(original.Envelope!.EnvelopeCacheKey, identity.RecordId);
        Assert.AreEqual(original.Envelope.RevisionTimestampUtcMicroseconds, identity.Revision);
        Assert.IsTrue(identity.Revision > 0);
        Assert.IsNull(typeof(TcpRecordReference).GetProperty(nameof(IEnvelopeIdentity.RecordId))!.SetMethod);
        Assert.IsNull(typeof(TcpRecordReference).GetProperty(nameof(IEnvelopeIdentity.Revision))!.SetMethod);

        await using var reconnected = new TcpRepository<IRemotePerson>(Profiles(host));
        original.Name = "from original";
        var second = await reconnected.SaveAsync(original);
        Assert.AreEqual("from original", second.Name);
        Assert.IsTrue(second.Envelope!.Revision > identity.Revision);
        await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(async () => await reconnected.SaveAsync(canonical));
        var byId = (await reconnected.GetByRecordIdAsync(identity.RecordId))!;
        byId.Name = "from exact key";
        await reconnected.SaveAsync(byId);
        var search = (await reconnected.SearchFirstAsync(x => x.Name == "from exact key"))!;
        search.Name = "from search";
        var accepted = await reconnected.SaveAsync(search);
        Assert.AreEqual(identity.RecordId, accepted.Envelope!.RecordId);
        Assert.IsTrue(await reconnected.DeleteAsync(search));
        Assert.IsNull(await reconnected.GetByRecordIdAsync(identity.RecordId));
    }

    [TestMethod]
    public async Task RecordIdentity_ReplacingOrRemovingAnEnvelopeCannotRetargetTheIssuedObject()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await RecordHost(store);
        await using var repo = new TcpRepository<IRemotePerson>(Profiles(host));
        var first = await Seed(repo, "first", 0);
        var second = await Seed(repo, "second", 0);
        var property = typeof(RemotePerson).GetProperty(nameof(RemotePerson.Envelope))!;
        property.SetValue(first, second.Envelope);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await repo.SaveAsync(first));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await repo.DeleteAsync(first));
        var detached = new RemotePerson { Name = "replacement" };
        property.SetValue(detached, second.Envelope);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await repo.SaveAsync(detached));
        property.SetValue(first, null);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await repo.SaveAsync(first));
        Assert.AreEqual("first", (await repo.GetByRecordIdAsync("first"))!.Name);
        Assert.AreEqual("second", (await repo.GetByRecordIdAsync("second"))!.Name);
    }

    [TestMethod]
    public async Task RecordIdentity_RejectsMismatchedTargetsBeforeAnyBatchWritePolicyOrPublication()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var rules = new ProfileRules();
        await using var host = await RecordHost(store, rules);
        await using var repo = new TcpRepository<IRemotePerson>(Profiles(host));
        var first = await Seed(repo, "first", 0);
        var second = await Seed(repo, "second", 0);
        int approvals = 0;
        rules.OnSave = () => approvals++;
        var before = await repo.ReadDeltaAsync(null, []);
        await using (var session = await TcpEncodedEnvelopeStore.ConnectAsync(Profiles(host).Connection))
        {
            byte[] proof = TcpRecordProtocol.ReadProof((await session.GetAsync("first"))!);
            var edit = ProfileFields.EncodeEdit(new RemotePerson { Name = "edit" });
            var a = new EncodedMutation("first", edit) { ExpectedRevision = first.Envelope!.Revision, IdentityProof = proof };
            var b = new EncodedMutation("second", edit) { ExpectedRevision = second.Envelope!.Revision, IdentityProof = proof };
            var remove = new EncodedStoreRequest { Command = EncodedStoreCommand.CommitRecords,
                Mutations = [b with { Payload = null }] };
            await Rejected(RemoteErrorCode.Unauthorized, async () => await session.ExecuteAsync(remove));
            await Rejected(RemoteErrorCode.Unauthorized, async () => await session.ExecuteAsync(remove with
                { Mutations = [a with { ExpectedRevision = b.ExpectedRevision, Payload = null }] }));
            await Rejected(RemoteErrorCode.Unauthorized, async () => await session.ExecuteAsync(remove with
                { Mutations = [a with { Key = b.Key, Payload = null }] }));
            await session.ExecuteAsync(new() { Command = EncodedStoreCommand.ReserveRevisions, PageSize = 2 });
            await Rejected(RemoteErrorCode.Unauthorized, async () => await session.ExecuteAsync(remove with { Mutations = [a, b] }));
            var damaged = proof.ToArray();
            damaged[^1] ^= 1;
            await Rejected(RemoteErrorCode.Unauthorized, async () => await session.ExecuteAsync(remove with
                { Mutations = [a with { IdentityProof = damaged }, b] }));
        }
        Assert.AreEqual(0, approvals);
        var after = await repo.ReadDeltaAsync(before.Cursor, []);
        Assert.AreEqual(0, after.Records.Count);
        Assert.AreEqual(0, after.DeletedPhysicalKeys.Count);
        Assert.AreEqual("first", (await repo.GetByRecordIdAsync("first"))!.Name);
        Assert.AreEqual("second", (await repo.GetByRecordIdAsync("second"))!.Name);
        first.Name = "edited";
        second.Name = "also edited";
        var accepted = await repo.SaveManyAsync([first, second]);
        Assert.AreEqual(2, approvals);
        Assert.AreEqual(2, accepted.Count);
        Assert.IsTrue(await repo.DeleteAsync(first));
        Assert.IsTrue(await repo.DeleteAsync(accepted[1]));
    }

    [TestMethod]
    public async Task RecordIdentity_SharedReadersMustUseTheirOwnProofEvenForTheSameAuthorizedRevision()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            Stores = [ProfileRegistration(store)],
            DefaultAccessPolicy = UnrestrictedDataAccessPolicy.Instance
        });
        await using var owner = new TcpRepository<IRemotePerson>(Profiles(host));
        await using var other = new TcpRepository<IRemotePerson>(Profiles(host, "parent-b"));
        var original = await Seed(owner, "same", 0);
        var shared = (await other.GetByRecordIdAsync("same"))!;
        Assert.AreEqual(original.Envelope!.Revision, shared.Envelope!.Revision);
        await Rejected(RemoteErrorCode.Unauthorized, async () => await other.SaveAsync(original));
        await Rejected(RemoteErrorCode.Unauthorized, async () => await other.DeleteAsync(original));
        shared.Name = "authorized edit";
        await other.SaveAsync(shared);
        Assert.AreEqual("authorized edit", (await owner.GetByRecordIdAsync("same"))!.Name);
    }

    [TestMethod]
    public async Task RecordIdentity_UnsupportedFormatIsRefusedAndCacheUsesTheActualRecordFormat()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await RecordHost(store);
        var options = Profiles(host);
        var connection = options.Connection;
        var manifest = connection.Manifest;
        var oldFormat = "IDB-record-v1:direct:" + ProfileFields.SchemaId + ":" + Manifest().EnvelopeFormat;
        Assert.AreNotEqual(oldFormat, manifest.EnvelopeFormat);
        await Rejected(RemoteErrorCode.IncompatibleManifest, async () =>
        {
            await using var old = await TcpEncodedEnvelopeStore.ConnectAsync(connection with
                { Manifest = manifest with { EnvelopeFormat = oldFormat } });
        });
        await using var client = new TcpRepository<IRemotePerson>(options);
        string?[] fields = [connection.Host, connection.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            connection.TargetHost, connection.StoreAlias, manifest.ContractIdentity, manifest.ContractVersion,
            Issuer, "parent-a", "data-policy-v1", DataAccessScope.Partitioned(Issuer, "parent-a").Identity, manifest.EnvelopeFormat];
        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(fields)));
        Assert.AreEqual(expected, await client.GetCacheIdentityAsync());
        await using var other = new TcpRepository<IRemotePerson>(Profiles(host, "parent-b"));
        Assert.AreNotEqual(expected, await other.GetCacheIdentityAsync());
    }

    [TestMethod]
    public async Task RecordIdentity_ExplicitDetachedEditsMustMatchExactlyAndCannotReplaceStaleValues()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await RecordHost(store);
        await using var repo = new TcpRepository<IRemotePerson>(Profiles(host));
        var initial = await Seed(repo, "number-6", 0);
        var condition = new EnvelopeWriteCondition(initial.Envelope!.Revision);
        var changed = await repo.SaveWithExtensionMetadataAsync(new RemotePerson { Name = "updated" },
            "number-6", null, condition);
        Assert.IsTrue(changed.Envelope!.Revision > initial.Envelope.Revision);
        Assert.AreEqual("number-6", changed.Envelope.RecordId);
        var stale = new RemotePerson { Name = "old" };
        await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(async () =>
            await repo.SaveWithExtensionMetadataAsync(stale, "number-6", null, condition));
        // A failed attempt must not leave the newer record's proof on the stale object.
        typeof(RemotePerson).GetProperty(nameof(RemotePerson.Envelope))!.SetValue(stale, changed.Envelope);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await repo.SaveAsync(stale));
        Assert.AreEqual("updated", (await repo.GetByRecordIdAsync("number-6"))!.Name);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(127)]
    [DataRow(128)]
    [DataRow(1024)]
    public void RecordIdentity_PreservesV2BytesAcrossUtf8LengthAndBufferBoundaries(int length)
    {
        const string id = "item-\u03b1";
        const long revision = 123456789;
        var subject = new string('\u00e9', length);
        var manifest = Manifest() with { ContractSchemaHash = new string('s', length) };
        var scope = DataAccessScope.Partitioned(Issuer, "team");
        var secret = RandomNumberGenerator.GetBytes(32);
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, new UTF8Encoding(false, true), leaveOpen: true))
        {
            writer.Write("InterfaceDB/record-identity/v2");
            writer.Write("people");
            writer.Write(manifest.ContractIdentity);
            writer.Write(manifest.ContractVersion);
            writer.Write(manifest.ContractSchemaHash);
            writer.Write(manifest.EnvelopeFormat);
            writer.Write(scope.Identity);
            writer.Write(Issuer);
            writer.Write(subject);
        }
        var message = new byte[32 + sizeof(long) + Encoding.UTF8.GetByteCount(id)];
        SHA256.HashData(stream.ToArray(), message.AsSpan(0, 32));
        BinaryPrimitives.WriteInt64LittleEndian(message.AsSpan(32), revision);
        Encoding.UTF8.GetBytes(id, message.AsSpan(32 + sizeof(long)));
        var expected = HMACSHA256.HashData(secret, message);
        var proofs = new TcpRecordProofs(secret, "people", manifest, scope, new(Issuer, subject));
        var actual = new byte[TcpRecordProofs.Size];
        proofs.Write(id, revision, actual);
        CollectionAssert.AreEqual(expected, actual);
        proofs.Verify(new(id, null) { ExpectedRevision = revision, IdentityProof = expected });
    }

    [TestMethod]
    public void RecordIdentity_ContextIncludesAliasScopeAccountSchemaAndMode()
    {
        var secret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var format = TcpRecordProtocol.Format(Manifest().EnvelopeFormat, ProfileFields.SchemaId);
        var manifest = Manifest() with { EnvelopeFormat = format };
        var scope = DataAccessScope.Partitioned(Issuer, "family");
        var issuer = new TcpRecordProofs(secret, "people", manifest, scope, new(Issuer, "alice"));
        var proof = new byte[TcpRecordProofs.Size];
        const string id = "account-\u03b1-5";
        issuer.Write(id, 21, proof);
        var edit = new EncodedMutation(id, [1]) { ExpectedRevision = 21, IdentityProof = proof };
        issuer.Verify(edit);
        void Refuses(TcpRecordProofs verifier) => Assert.ThrowsExactly<UnauthorizedAccessException>(() => verifier.Verify(edit));
        Refuses(new(secret, "other", manifest, scope, new(Issuer, "alice")));
        Refuses(new(secret, "people", manifest, DataAccessScope.Partitioned(Issuer, "other"), new(Issuer, "alice")));
        Refuses(new(secret, "people", manifest, scope, new(Issuer, "bob")));
        Refuses(new(secret, "people", manifest, scope, new("different", "alice")));
        Refuses(new(secret, "people", manifest with { ContractVersion = "2" }, scope, new(Issuer, "alice")));
        Refuses(new(secret, "people", manifest with { ContractSchemaHash = "other" }, scope, new(Issuer, "alice")));
        Refuses(new(secret, "people", manifest with { EnvelopeFormat = TcpRecordProtocol.Format(
            Manifest().EnvelopeFormat, ProfileFields.SchemaId, synchronized: true) }, scope, new(Issuer, "alice")));
        var longKey = new string('a', 4096);
        var longProof = new byte[TcpRecordProofs.Size];
        issuer.Write(longKey, 42, longProof);
        issuer.Verify(new(longKey, null) { ExpectedRevision = 42, IdentityProof = longProof });
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => issuer.Verify(edit with { IdentityProof = null }));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => issuer.Verify(edit with { IdentityProof = proof[..^1] }));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => issuer.Verify(edit with { ExpectedRevision = 0 }));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => issuer.Verify(new(id, null) { ExpectedRevision = 0 }));
    }

    [TestMethod]
    public async Task RecordIdentity_InvalidSigningKeyDoesNotStartAProtectedHost()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
        {
            await using var unexpected = await TcpStoreHost.StartAsync(HostOptions(store) with
            {
                Stores = [ProfileRegistration(store)],
                RecordIdentitySigningKey = new IdentitySigningKeys(new byte[31])
            });
        });
        // Opaque stores never evaluate a record signing key.
        await using var opaque = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            RecordIdentitySigningKey = new IdentitySigningKeys([])
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RecordIdentity_HostRestartsHonorOnlyTheSameDedicatedKey(bool persistent)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        byte[] secret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var options = HostOptions(store) with
        {
            Stores = [ProfileRegistration(store)],
            RecordIdentitySigningKey = persistent ? new IdentitySigningKeys(secret) : null
        };
        var borrowed = secret.ToArray();
        IRemotePerson item;
        await using (var first = await TcpStoreHost.StartAsync(options))
        await using (var client = new TcpRepository<IRemotePerson>(Profiles(first)))
            item = await Seed(client, "retained", 0);
        CollectionAssert.AreEqual(borrowed, secret);
        await using (var second = await TcpStoreHost.StartAsync(options))
        await using (var client = new TcpRepository<IRemotePerson>(Profiles(second)))
        {
            item.Name = "after";
            if (persistent) await client.SaveAsync(item);
            else await Rejected(RemoteErrorCode.Unauthorized, async () => await client.SaveAsync(item));
            var fresh = (await client.GetByRecordIdAsync("retained"))!;
            Assert.AreEqual(persistent ? "after" : "retained", fresh.Name);
            fresh.Name = "reloaded";
            await client.SaveAsync(fresh);
            Assert.AreEqual("reloaded", (await client.GetByRecordIdAsync("retained"))!.Name);
        }
        CollectionAssert.AreEqual(borrowed, secret);
    }
}
