// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private sealed class TenantRecordRules : ITcpRecordWritePolicy<ITenantRecord>
    {
        public bool PrepareSave(DataAccessContext context, string recordId, ITenantRecord? current, ITenantRecord candidate)
            => !string.IsNullOrWhiteSpace(candidate.Text);

        public bool AllowDelete(DataAccessContext context, string recordId, ITenantRecord current) => false;
    }

    [TestMethod]
    public async Task RecordAccess_ContractClaimPolicyStillValidatesEveryStoredOwnerBeforeCommit()
    {
        var config = new TenantConfig();
        var codec = new BinaryObjectSerializer<ITenantRecord>(runtimeTypeAllowlist: new(typeof(TenantRecord)));
        var policy = new ContractDataAccessPolicy<ITenantRecord>(new AccessPolicyEnvelopeReader<ITenantRecord>(codec, config));
        var fields = new TcpRecordFields<ITenantRecord>("tenant-v1", () => new TenantRecord())
            .Editable(x => x.Text).Editable(x => x.TenantId);
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var manifest = Manifest() with { ContractIdentity = "TenantRecord" };
        var registration = new TcpStoreRegistration("people", manifest, store)
            .WithRecordAccess(config, codec, fields, new TenantRecordRules());
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await TcpStoreHost.StartAsync(HostOptions(store) with
            { Stores = [registration] }));
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
            { Stores = [registration with { AccessPolicy = policy }] });
        TcpRepository<ITenantRecord> ClientFor(string subject, string tenant) => new(new TcpRepositoryOptions<ITenantRecord>
        {
            Contract = config, RuntimeTypes = new(typeof(TenantRecord)),
            Connection = Options(host, Token(subject, additionalClaims: new() { ["tenant_id"] = tenant })).Connection
                with { Manifest = manifest }
        }.WithRecordAccess(fields));
        await using var owner = ClientFor("a", "tenant-a");
        await using var shared = ClientFor("b", "tenant-a");
        await using var other = ClientFor("c", "tenant-c");
        var existing = await owner.SaveAsync(new TenantRecord { TenantId = "tenant-a", Text = "original" });
        existing.Text = "edited";
        await Rejected(RemoteErrorCode.Unauthorized, async () => await owner.SaveManyAsync([
            existing, new TenantRecord { TenantId = "tenant-c", Text = "invalid" }]));
        Assert.AreEqual("original", (await shared.QuerySingleAsync(_ => true)).Text);
        Assert.IsNull(await other.QueryFirstAsync(_ => true));
    }

    private sealed class RecordTestStore(IEncodedEnvelopeStore inner) : IEncodedEnvelopeStore
    {
        internal Action<EncodedStoreRequest>? Completed { get; set; }
        public EncodedStoreCapabilities Capabilities => inner.Capabilities;
        public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken token = default)
        {
            var result = await inner.ExecuteAsync(request, token);
            Completed?.Invoke(request);
            return result;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RecordAccess_RevocationBeforeAndAfterCommitHaveDistinctOutcomes(bool policyThrows)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(store);
        var allowed = true;
        var rules = new ProfileRules { OnSave = () => Volatile.Write(ref allowed, false) };
        var baseline = HostOptions(adapter);
        await using var host = await TcpStoreHost.StartAsync(baseline with
        {
            Stores = [ProfileRegistration(adapter, rules)],
            AuthorizeIdentity = (identity, alias, operations) => Volatile.Read(ref allowed)
                ? baseline.AuthorizeIdentity!(identity, alias, operations)
                : policyThrows ? throw new EncodedStoreRequestRejectedException(RemoteErrorCode.InvalidRequest, "rejected") : false
        });
        await using var client = new TcpRepository<IRemotePerson>(Profiles(host));
        var input = new RemotePerson { Name = "edit" };
        await Rejected(RemoteErrorCode.Unauthorized, async () => await client.SaveAsync(input));
        Assert.IsNull(input.Envelope);
        Assert.AreEqual(0, (await store.EnumerateAsync(10)).Records!.Length);
        rules.OnSave = null;
        Volatile.Write(ref allowed, true);
        adapter.Completed = request => { if (request.IsMutation) Volatile.Write(ref allowed, false); };
        var unknown = await Assert.ThrowsExactlyAsync<RemoteRepositoryCommitOutcomeUnknownException>(
            async () => await client.SaveAsync(input));
        Assert.IsFalse(TcpRepositoryAvailability.IsUnavailable(unknown));
        Assert.IsNull(input.Envelope);
        Volatile.Write(ref allowed, true);
        adapter.Completed = request => { if (request.Command == EncodedStoreCommand.Enumerate) Volatile.Write(ref allowed, false); };
        await Rejected(RemoteErrorCode.Unauthorized, async () => await client.QueryFirstAsync(_ => true));
        adapter.Completed = null;
        Volatile.Write(ref allowed, true);
        var committed = await client.QuerySingleAsync(_ => true);
        Assert.AreEqual(unknown.AttemptedRevisions.Single().Value, committed.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.AreEqual(42, committed.Score);
    }

    [TestMethod]
    public void RecordAccess_ChangesReuseVisiblePagesAndFilterEveryPrivateClock()
    {
        var first = new EncodedRecord("first", []);
        var last = new EncodedRecord("last", []);
        var clock = new EncodedRecord(RepositoryRevisionStore.ClockKey, []);
        var page = new EncodedStoreResponse { Records = [first, last], Payload = [1], NextAfterKey = "cursor" };
        Assert.AreSame(page, TcpRecordSession<IRemotePerson>.VisibleChanges(page));

        var mixed = page with { Records = [clock, first, clock, last] };
        var result = TcpRecordSession<IRemotePerson>.VisibleChanges(mixed);
        Assert.HasCount(4, mixed.Records!);
        Assert.HasCount(2, result.Records!);
        Assert.AreSame(first, result.Records![0]);
        Assert.AreSame(last, result.Records[1]);
        Assert.AreEqual(page.NextAfterKey, result.NextAfterKey);
        Assert.AreSame(page.Payload, result.Payload);
        Assert.IsEmpty(TcpRecordSession<IRemotePerson>.VisibleChanges(page with { Records = [clock] }).Records!);
    }

    [TestMethod]
    public async Task RecordAccess_ChangeHintsAndDeltasOnlyIncludeCommittedAuthorizedViews()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await RecordHost(store);
        await using var writer = new TcpRepository<IRemotePerson>(Profiles(host));
        await using var listener = new TcpRepository<IRemotePerson>(Profiles(host));
        await using var other = new TcpRepository<IRemotePerson>(Profiles(host, "parent-b"));
        // Establish the journal epoch before reading the cursor. The first write to an empty
        // partition creates its epoch, for which an earlier empty cursor needs a fresh snapshot.
        await writer.SaveAsync(new RemotePerson { Name = "baseline" });
        int hints = 0;
        await using var subscription = listener.SubscribeChanges(() =>
        {
            Interlocked.Increment(ref hints);
            return ValueTask.CompletedTask;
        });
        await subscription.Ready.WaitAsync(TimeSpan.FromSeconds(5));
        await Until(() => Task.FromResult(Volatile.Read(ref hints) == 1));
        var initial = await listener.ReadDeltaAsync(null, []);
        Assert.IsTrue(initial.IsSnapshot);
        Assert.AreEqual("baseline", initial.Records.Single().Name);
        await other.SaveAsync(new RemotePerson { Name = "other" });
        await Rejected(RemoteErrorCode.Unauthorized, async () => await writer.SaveAsync(new RemotePerson { Name = "reject" }));
        var unchanged = await listener.ReadDeltaAsync(initial.Cursor, []);
        Assert.AreEqual(0, unchanged.Records.Count);
        Assert.AreEqual(1, Volatile.Read(ref hints));
        var saved = await writer.SaveAsync(new RemotePerson { Name = "allowed", Score = 99 });
        await Until(() => Task.FromResult(Volatile.Read(ref hints) >= 2));
        var changes = await listener.ReadDeltaAsync(unchanged.Cursor, []);
        Assert.IsFalse(changes.IsSnapshot);
        Assert.AreEqual(42, changes.Records.Single().Score);
        Assert.IsNull(changes.Records.Single().Envelope!.ExtensionMetadata);
        Assert.IsTrue(await writer.DeleteAsync(saved));
        var removed = await listener.ReadDeltaAsync(changes.Cursor, []);
        Assert.AreEqual(saved.Envelope!.EnvelopeCacheKey, removed.DeletedPhysicalKeys.Single());
        Assert.AreEqual(0, removed.Records.Count);
    }

    [TestMethod]
    public async Task RecordAccess_CollectionPermissionsRequireReadAndReadOnlyCannotMutate()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await RecordHost(store);
        var options = Profiles(host);
        await using var owner = new TcpRepository<IRemotePerson>(options);
        var saved = await Seed(owner, "record", 0);
        const EncodedStoreCapabilities collection = EncodedStoreCapabilities.DurableCommits
            | EncodedStoreCapabilities.GetMany | EncodedStoreCapabilities.Enumerate;
        await using (var limited = await TcpEncodedEnvelopeStore.ConnectAsync(options.Connection with { RequiredCapabilities = collection }))
        {
            foreach (var request in new EncodedStoreRequest[]
            {
                new() { Command = EncodedStoreCommand.Enumerate, PageSize = 5 },
                new() { Command = EncodedStoreCommand.Changes, PageSize = 5 },
                new() { Command = EncodedStoreCommand.GetMany, Keys = ["record"] }
            })
                await Rejected(RemoteErrorCode.UnsupportedCapability, async () => await limited.ExecuteAsync(request));
        }
        await using var reader = new TcpRepository<IRemotePerson>(options with
        { Connection = options.Connection with { RequiredCapabilities = collection | EncodedStoreCapabilities.Read } });
        var view = await reader.QuerySingleAsync(_ => true);
        Assert.AreEqual(saved.Name, view.Name);
        view.Name = "change";
        await Rejected(RemoteErrorCode.UnsupportedCapability, async () => await reader.SaveAsync(view));
        await Rejected(RemoteErrorCode.UnsupportedCapability, async () => await reader.DeleteAsync(view));
        Assert.AreEqual(saved.Name, (await owner.QuerySingleAsync(_ => true)).Name);
    }

    [TestMethod]
    public async Task RecordAccess_ReplyBudgetPreventsCreatingAnUnreadableSnapshot()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await RecordHost(store);
        await using var client = new TcpRepository<IRemotePerson>(Profiles(host) with { MaximumSnapshotBytes = 16 + TcpRecordProofs.Size });
        var item = new RemotePerson { Name = "longer than the allowed snapshot" };
        await Rejected(RemoteErrorCode.LimitExceeded, async () => await client.SaveAsync(item));
        Assert.IsNull(item.Envelope);
        Assert.AreEqual(0, (await store.EnumerateAsync(10)).Records!.Length);
        var small = await client.SaveAsync(new RemotePerson { Name = "a" });
        Assert.AreEqual(42, small.Score);
        Assert.AreEqual("a", (await client.QuerySingleAsync(_ => true)).Name);
    }
}
