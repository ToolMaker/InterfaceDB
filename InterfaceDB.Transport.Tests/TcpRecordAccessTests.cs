// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using InterfaceDB.Contracts;
using InterfaceDB.Development.Samples.TcpRepository;
using InterfaceDB.Development.Samples.TcpStore.Host;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Serialization.MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private static readonly TcpRecordFields<IRemotePerson> ProfileFields =
        new TcpRecordFields<IRemotePerson>("profile-v1", () => new RemotePerson())
            .Editable(p => p.Name).ReadOnly(p => p.Score);

    private sealed class NormalizingView : IRemotePerson
    {
        private string _name = "";
        public string Name { get => _name; set => _name = value.Trim(); }
        public int Score { get; set; }
        public IObjectEnvelope<IRemotePerson>? Envelope => null;
    }

    [TestMethod]
    public void RecordAccess_DirectIndexReaderUsesOnlyApprovedAutoPropertiesAndValidatesEntireView()
    {
        var created = 0;
        var fields = TcpRecordFields<IRemotePerson>.ForAutoProperties("profile-v1", () =>
        {
            created++;
            return new RemotePerson();
        }).Editable(p => p.Name).ReadOnly(p => p.Score);
        Assert.AreEqual(ProfileFields.SchemaId, fields.SchemaId);
        var encoded = fields.EncodeView(new RemotePerson { Name = "Alice", Score = 42 });
        var approved = (ITcpSearchFields)fields;
        var read = approved.BindScalarReader(["Score", "Name"])!;
        CollectionAssert.AreEqual(new object[] { 42, "Alice" }, read(encoded));
        Assert.AreEqual(0, created);
        var subset = approved.BindScalarReader(["Name"])!;
        Assert.ThrowsExactly<InvalidDataException>(() => subset(new byte[] { 0x92, 0xa1, 0x61, 0x2a, 0x00 }));
        Assert.ThrowsExactly<InvalidOperationException>(() => approved.BindScalarReader(["Name", "Name"]));
        Assert.ThrowsExactly<InvalidOperationException>(() => approved.BindScalarReader(["Envelope"]));
        Assert.IsNull(((ITcpSearchFields)ProfileFields).BindScalarReader(["Name"]));
        Assert.ThrowsExactly<ArgumentException>(() => TcpRecordFields<IRemotePerson>
            .ForAutoProperties("normalizing", () => new NormalizingView()).Editable(p => p.Name));
        Assert.AreEqual("Alice", fields.DecodeView(encoded).Name);
        Assert.AreEqual(1, created);
    }

    private sealed class ProfileRules : ITcpRecordWritePolicy<IRemotePerson>
    {
        internal bool Deletes { get; set; } = true;
        internal Action? OnSave { get; set; }
        public bool PrepareSave(DataAccessContext context, string recordId, IRemotePerson? current, IRemotePerson candidate)
        {
            OnSave?.Invoke();
            if (context.Identity?.SecurityIdentity is null || candidate.Name == "reject") return false;
            candidate.Name = candidate.Name.Trim();
            if (current is null) candidate.Score = 42;
            return candidate.Score == (current?.Score ?? 42);
        }
        public bool AllowDelete(DataAccessContext context, string recordId, IRemotePerson current) => Deletes;
    }

    private static TcpStoreRegistration ProfileRegistration(IEncodedEnvelopeStore store, ProfileRules? rules = null)
        => new TcpStoreRegistration("people", Manifest(), store).WithRecordAccess(new PersonConfig(),
            new BinaryObjectSerializer<IRemotePerson>(runtimeTypeAllowlist: new(typeof(RemotePerson))),
            ProfileFields, rules ?? new());

    private ValueTask<TcpStoreHost> RecordHost(IEncodedEnvelopeStore store, ProfileRules? rules = null)
        => TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [ProfileRegistration(store, rules)] });

    private TcpRepositoryOptions<IRemotePerson> Profiles(TcpStoreHost host, string user = "parent-a")
        => Options(host, Token(user)).WithRecordAccess(ProfileFields);

    private static async Task Rejected(RemoteErrorCode code, Func<Task> operation)
    {
        var error = await Assert.ThrowsExactlyAsync<RemoteStoreException>(operation);
        Assert.AreEqual(code, error.Code);
    }

    [TestMethod]
    public async Task RecordAccess_SampleClientUsesTheSelectedViewAndKeepsSubjectsSeparate()
    {
        Directory.CreateDirectory(_root);
        var contract = new ExampleProfileConfig();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "data"));
        var registration = new TcpStoreRegistration("people", ExampleProfileConfig.RecordManifest, store)
            .WithRecordAccess(contract, new BinaryObjectSerializer<IExampleProfile>(runtimeTypeAllowlist: new(typeof(ExampleProfile))),
                ExampleProfileConfig.Fields, new ProfileWritePolicy()).WithServerSearch();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [registration] });
        var configFile = Path.Combine(_root, "client.json");
        await File.WriteAllBytesAsync(Path.Combine(_root, "root.cer"), _certificates.Root.Export(X509ContentType.Cert));
        await File.WriteAllTextAsync(configFile, JsonSerializer.Serialize(new ExampleClientConfiguration
        {
            Host = "127.0.0.1", Port = host.LocalEndPoint.Port, StoreAlias = "people", ProfileRecordAccess = true,
            ServerCaCertificatePath = "root.cer", DevelopmentCaWithoutRevocation = true
        }));
        async Task<JsonElement> Command(string subject, params string[] arguments)
        {
            var token = Token(subject);
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _root,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add(typeof(ExampleProfile).Assembly.Location);
            start.ArgumentList.Add(configFile);
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            start.Environment["IDB_USER_ACCESS_TOKEN"] = token;
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
            Assert.IsFalse(((await output) + await errors).Contains(token, StringComparison.Ordinal));
            Assert.AreEqual(0, process.ExitCode, await errors);
            return JsonSerializer.Deserialize<JsonElement>(await output);
        }
        Assert.AreEqual(1, (await Command("alice", "create", "Alice")).GetProperty("counter").GetInt32());
        Assert.IsFalse((await Command("bob", "read")).GetProperty("found").GetBoolean());
        var renamed = await Command("alice", "rename", "Alice Smith");
        Assert.AreEqual(2, renamed.GetProperty("counter").GetInt32());
        Assert.AreEqual("Alice Smith", renamed.GetProperty("name").GetString());
        Assert.IsTrue((await Command("alice", "exact", "Alice Smith")).GetProperty("found").GetBoolean());
        Assert.IsTrue((await Command("alice", "prefix", "Ali")).GetProperty("found").GetBoolean());
        Assert.IsTrue((await Command("alice", "suffix", "Smith")).GetProperty("found").GetBoolean());
        Assert.IsFalse((await Command("bob", "suffix", "Smith")).GetProperty("found").GetBoolean());
        Assert.IsFalse((await Command("alice", "delete")).GetProperty("found").GetBoolean());
        Assert.IsFalse((await Command("alice", "read")).GetProperty("found").GetBoolean());
    }

    [TestMethod]
    public async Task RecordAccess_TypedSaveReturnsOnlyApprovedFieldsAndFreshRevisions()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await RecordHost(store);
        await using var services = new ServiceCollection().AddTcpRepository(Profiles(host)).BuildServiceProvider();
        var repo = services.GetRequiredService<InterfaceDB.Repositories.IRepository<IRemotePerson>>();
        var original = new RemotePerson { Name = " Alice ", Score = 99999 };
        var saved = await repo.SaveAsync(original);
        Assert.AreEqual("Alice", saved.Name);
        Assert.AreEqual(42, saved.Score);
        var key = saved.Envelope!.EnvelopeCacheKey;
        var revision = saved.Envelope.RevisionTimestampUtcMicroseconds;
        Assert.IsTrue(revision > 0);
        Assert.AreEqual(revision, original.Envelope!.RevisionTimestampUtcMicroseconds);
        var stale = await repo.QuerySingleAsync(_ => true);
        saved.Score = -5;
        saved.Name = "B";
        saved.Envelope.ExtensionMetadata = [1, 2, 3];
        saved.Envelope.CacheObjectInstance = true;
        saved.Envelope.Location = "client-only";
        saved.Envelope.VersionTag = "other";
        saved.Envelope.ImplementationTypeName = "other";
        var updated = await repo.SaveAsync(saved);
        Assert.AreEqual(42, updated.Score);
        Assert.AreEqual(key, updated.Envelope!.EnvelopeCacheKey);
        Assert.AreEqual(key, updated.Envelope.Location);
        Assert.AreEqual("1.0.0", updated.Envelope.VersionTag);
        Assert.IsFalse(updated.Envelope.CacheObjectInstance);
        Assert.IsNull(updated.Envelope.ExtensionMetadata);
        Assert.IsTrue(updated.Envelope.RevisionTimestampUtcMicroseconds > revision);
        Assert.AreEqual("B", (await repo.SearchFirstAsync(p => p.Score == 42))!.Name);
        await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(async () => await repo.SaveAsync(stale));
        await Assert.ThrowsExactlyAsync<WriteConflictException<IRemotePerson>>(async () => await repo.DeleteAsync(stale));
        Assert.IsTrue(await repo.DeleteAsync(updated));
        Assert.IsNull(await repo.QueryFirstAsync(_ => true));
    }

    [TestMethod]
    public async Task RecordAccess_ExistingMetadataRemainsInStorageAndAllReadPathsUseOnlyTheView()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var privateData = "private-host-metadata"u8.ToArray();
        const string id = "abc-6";
        long revision;
        await using (var originalHost = await Host(store))
        await using (var legacy = Client(originalHost, "parent-a"))
        {
            var seeded = await legacy.SaveWithExtensionMetadataAsync(new RemotePerson { Name = "old", Score = 73 },
                id, privateData, new EnvelopeWriteCondition(0, ExpectedMissing: true));
            revision = seeded.Envelope!.RevisionTimestampUtcMicroseconds;
        }
        await using (var host = await RecordHost(store))
        {
            var options = Profiles(host);
            await using (var transport = await TcpEncodedEnvelopeStore.ConnectAsync(options.Connection))
            {
                var payload = (await transport.GetAsync(id))!;
                Assert.AreEqual(new TcpRecordReference(id, revision), TcpRecordProtocol.Reference(id, payload));
                CollectionAssert.AreEqual(ProfileFields.EncodeView(new RemotePerson { Name = "old", Score = 73 }),
                    payload[TcpRecordProtocol.HeaderBytes..]);
                Assert.IsTrue(payload.AsSpan().IndexOf("IDB6"u8) < 0);
                Assert.IsTrue(payload.AsSpan().IndexOf(privateData) < 0);
                Assert.IsFalse(Encoding.UTF8.GetString(payload).Contains(nameof(RemotePerson)));
                CollectionAssert.AreEqual(payload, (await transport.EnumerateAsync(1)).Records!.Single().Payload);
                var many = await transport.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany, Keys = [id, "missing"] });
                CollectionAssert.AreEqual(payload, many.Records!.Single().Payload);
                await Rejected(RemoteErrorCode.InvalidRequest, async () => await transport.GetAsync(RepositoryRevisionStore.ClockKey));
            }
            await using var repo = new TcpRepository<IRemotePerson>(options);
            var item = await repo.QuerySingleAsync(_ => true);
            Assert.IsNull(item.Envelope!.ExtensionMetadata);
            item.Name = "updated";
            await repo.SaveAsync(item);
        }
        // Inspect the authoritative bytes in-process, outside a network session.
        var scope = new ScopedEncodedStore(store, DataAccessScope.Partitioned(Issuer, "parent-a"));
        var envelope = new BinaryObjectSerializer<IRemotePerson>().Deserialize((await scope.GetAsync(id))!);
        CollectionAssert.AreEqual(privateData, envelope.ExtensionMetadata);
        Assert.AreEqual("updated", envelope.ObjectInstance!.Name);
        Assert.AreEqual(73, envelope.ObjectInstance.Score);
        Assert.IsTrue(envelope.RevisionTimestampUtcMicroseconds > revision);
    }

    [TestMethod]
    public async Task RecordAccess_IsolatedIdsAndRevisionsAreBothRequiredOnTheServer()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await RecordHost(store);
        await using var owner = new TcpRepository<IRemotePerson>(Profiles(host));
        await using var other = new TcpRepository<IRemotePerson>(Profiles(host, "parent-b"));
        var saved = await Seed(owner, "same", 99);
        var revision = saved.Envelope!.RevisionTimestampUtcMicroseconds;
        Assert.IsNull(await other.QueryFirstByStorageKeyAsync("same"));
        var edit = ProfileFields.EncodeEdit(new RemotePerson { Name = "edited" });
        byte[] proof;
        await using (var first = await TcpEncodedEnvelopeStore.ConnectAsync(Profiles(host).Connection))
            proof = TcpRecordProtocol.ReadProof((await first.GetAsync("same"))!);
        var update = new EncodedStoreRequest { Command = EncodedStoreCommand.CommitRecords,
            Mutations = [new("same", edit) { ExpectedRevision = revision, IdentityProof = proof }] };
        var remove = update with { Mutations = [new("same", null) { ExpectedRevision = revision, IdentityProof = proof }] };
        await using (var session = await TcpEncodedEnvelopeStore.ConnectAsync(Profiles(host, "parent-b").Connection))
        {
            await Rejected(RemoteErrorCode.Unauthorized, async () => await session.ExecuteAsync(remove));
            await session.ExecuteAsync(new() { Command = EncodedStoreCommand.ReserveRevisions, PageSize = 1 });
            await Rejected(RemoteErrorCode.Unauthorized, async () => await session.ExecuteAsync(update));
        }
        await Seed(other, "same", 0);
        saved.Name = "newer";
        var fresh = await owner.SaveAsync(saved);
        await using (var session = await TcpEncodedEnvelopeStore.ConnectAsync(Profiles(host).Connection))
        {
            await Rejected(RemoteErrorCode.RevisionConflict, async () => await session.ExecuteAsync(remove));
            await Rejected(RemoteErrorCode.InvalidRequest, async () => await session.ExecuteAsync(update));
            await session.ExecuteAsync(new() { Command = EncodedStoreCommand.ReserveRevisions, PageSize = 1 });
            await Rejected(RemoteErrorCode.RevisionConflict, async () => await session.ExecuteAsync(update));
            await Rejected(RemoteErrorCode.RevisionConflict, async () => await session.ExecuteAsync(update with
                { Mutations = [new("same", edit) { ExpectedRevision = 0 }] }));
            Assert.AreEqual(fresh.Envelope!.RevisionTimestampUtcMicroseconds,
                TcpRecordProtocol.Reference("same", (await session.GetAsync("same"))!).Revision);
        }
        Assert.AreEqual("newer", (await owner.QuerySingleAsync(_ => true)).Name);
        Assert.AreEqual("same", (await other.QuerySingleAsync(_ => true)).Name);
    }

    [TestMethod]
    public async Task RecordAccess_RejectsIncompatibleSchemasOpaqueMutationsAndUnapprovedMetadata()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await RecordHost(store);
        await using var legacy = Client(host, "parent-a");
        await Rejected(RemoteErrorCode.IncompatibleManifest, async () => await legacy.InitializeAsync());
        var schema = new TcpRecordFields<IRemotePerson>("profile-v1", () => new RemotePerson())
            .Editable(p => p.Name).Editable(p => p.Score);
        await using var mismatch = new TcpRepository<IRemotePerson>(Options(host, Token("parent-a")).WithRecordAccess(schema));
        await Rejected(RemoteErrorCode.IncompatibleManifest, async () => await mismatch.InitializeAsync());
        await using (var session = await TcpEncodedEnvelopeStore.ConnectAsync(Profiles(host).Connection))
        {
            await Rejected(RemoteErrorCode.UnsupportedCapability, async () => await session.PutAsync("person", [1]));
            await Rejected(RemoteErrorCode.UnsupportedCapability, async () => await session.DeleteAsync("person"));
            await Rejected(RemoteErrorCode.UnsupportedCapability, async () => await session.ApplyBatchAsync([new("person", [1])]));
            await Rejected(RemoteErrorCode.Unauthorized, async () => await session.ExecuteAsync(new()
                { Command = EncodedStoreCommand.ReserveRevisions, Payload = BitConverter.GetBytes(14L), PageSize = 1 }));
            await session.ExecuteAsync(new() { Command = EncodedStoreCommand.ReserveRevisions, PageSize = 1 });
            foreach (var wrong in new byte[][] { [1], [.. ProfileFields.EncodeEdit(new RemotePerson()), 1],
                ProfileFields.EncodeView(new RemotePerson { Name = "name", Score = 9000 }) })
                await Rejected(RemoteErrorCode.InvalidRequest, async () => await session.ExecuteAsync(new()
                    { Command = EncodedStoreCommand.CommitRecords, Mutations = [new("person", wrong) { ExpectedRevision = 0 }] }));
        }
        await using var repo = new TcpRepository<IRemotePerson>(Profiles(host));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await repo.SaveWithExtensionMetadataAsync(new RemotePerson(), null, [1]));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await repo.SaveWithExtensionMetadataAsync(new RemotePerson(), "p", null,
                new EnvelopeWriteCondition(0, EnvelopeRevisionAction.Import, 15, ExpectedMissing: true)));
        Assert.IsNull(await repo.QueryFirstAsync(_ => true));
        Assert.AreEqual(0, (await store.EnumerateAsync(20)).Records!.Length);
    }

    [TestMethod]
    public async Task RecordAccess_FailedBatchDoesNotAdvanceClockOrPublishAnyRecord()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var rules = new ProfileRules { Deletes = false };
        await using var host = await RecordHost(store, rules);
        await using var repo = new TcpRepository<IRemotePerson>(Profiles(host));
        var saved = await repo.SaveManyAsync([new RemotePerson { Name = "first" }, new RemotePerson { Name = "second" }]);
        var scope = new ScopedEncodedStore(store, DataAccessScope.Partitioned(Issuer, "parent-a"));
        var before = await scope.GetAsync(RepositoryRevisionStore.ClockKey);
        Assert.IsNotNull(before);
        var revision = saved[0].Envelope!.RevisionTimestampUtcMicroseconds;
        Assert.AreEqual(revision + 1, saved[1].Envelope!.RevisionTimestampUtcMicroseconds);
        saved[0].Name = "edited";
        saved[1].Name = "reject";
        await Rejected(RemoteErrorCode.Unauthorized, async () => await repo.SaveManyAsync(saved));
        await Rejected(RemoteErrorCode.Unauthorized, async () => await repo.DeleteAsync(saved[0]));
        CollectionAssert.AreEqual(before, await scope.GetAsync(RepositoryRevisionStore.ClockKey));
        Assert.AreEqual(revision, saved[0].Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.AreEqual("first", (await repo.QueryFirstByStorageKeyAsync(saved[0].Envelope!.EnvelopeCacheKey))!.Name);
        Assert.AreEqual("second", (await repo.QueryFirstByStorageKeyAsync(saved[1].Envelope!.EnvelopeCacheKey))!.Name);
    }
}
