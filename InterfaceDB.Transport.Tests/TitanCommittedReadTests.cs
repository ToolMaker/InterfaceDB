using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Accounts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    private ValueTask<JournaledEncodedEnvelopeStore<BlockRecord, long>> OpenTitanAsync(
        TitanEdition edition = TitanEdition.Full, IDurableFileSystem? files = null)
        => JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(new BlockStoreFactory(files).Journal,
            Path.Combine(_root, "titan"), new BlockStoreOptions { MaximumRecordBytes = 16 * 1024 * 1024, Edition = edition });

    private sealed class PauseFlush : IDurableFileSystem, IDisposable
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Resume = new(false);
        internal volatile bool Armed;

        public void FlushFile(SafeFileHandle handle)
        {
            if (Armed && Started.TrySetResult() && !Resume.Wait(TimeSpan.FromSeconds(25)))
                throw new TimeoutException("The test did not release the write.");
            DurableFileSystem.Instance.FlushFile(handle);
        }
        public string DirectoryFlushStrategy => DurableFileSystem.Instance.DirectoryFlushStrategy;
        public void FlushDirectory(string path) => DurableFileSystem.Instance.FlushDirectory(path);
        public void PublishFile(string temporaryPath, string finalPath) => DurableFileSystem.Instance.PublishFile(temporaryPath, finalPath);
        public void ReplaceFile(string temporaryPath, string finalPath) => DurableFileSystem.Instance.ReplaceFile(temporaryPath, finalPath);
        public void Dispose() => Resume.Dispose();
    }

    [TestMethod]
    [DataRow(TitanEdition.Full, 8, true)]
    [DataRow(TitanEdition.Community, 8, true)]
    [DataRow(TitanEdition.Full, 1, false)]
    public async Task TitanCommittedRead_SecondClientSeesOldRecordDuringRealFlush(TitanEdition edition, int width, bool inline)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        using var files = new PauseFlush();
        await using var journal = await OpenTitanAsync(edition, files);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal, width));
        var options = fixture.Client(host, "admin");
        await using var writer = OpenUpdating(options);
        await using var reader = inline ? OpenUpdating(options) : new TcpRepository<IRemotePerson>(new()
        {
            Connection = options with { ReuseRepositoryConnections = false },
            Contract = new TcpRepositoryTests.PersonConfig(), RuntimeTypes = new(typeof(RemotePerson))
        });
        var saved = await writer.SaveAsync(new RemotePerson { Name = "before", Score = 10 }, ct);
        var other = await writer.SaveAsync(new RemotePerson { Name = "unrelated", Score = 20 }, ct);
        var key = saved.Envelope!.EnvelopeCacheKey;
        var oldRevision = saved.Envelope.RevisionTimestampUtcMicroseconds;
        if (inline) await reader.InitializeAsync(ct);
        saved.Name = "after";
        saved.Score = 11;
        files.Armed = true;
        var write = writer.SaveAsync(saved, ct).AsTask();
        IRemotePerson? stale;
        try
        {
            await files.Started.Task.WaitAsync(ct);
            stale = await reader.GetByRecordIdAsync(key, ct);
            Assert.AreEqual("before", stale!.Name);
            Assert.AreEqual(oldRevision, stale.Envelope!.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual("unrelated", (await reader.GetByRecordIdAsync(other.Envelope!.EnvelopeCacheKey, ct))!.Name);
            Assert.AreEqual(10, (await reader.SearchFirstAsync(p => p.Name == "before", ct))!.Score);
            Assert.AreEqual(10, (await reader.QueryFirstByStorageKeyAsync(key, ct))!.Score);
            Assert.AreEqual(10, (await reader.QuerySingleAsync(p => p.Name == "before", ct))!.Score);
            Assert.IsFalse(write.IsCompleted);
        }
        finally { files.Resume.Set(); }
        var committed = await write.WaitAsync(ct);
        var current = await reader.GetByRecordIdAsync(key, ct);
        Assert.AreEqual("after", current!.Name);
        Assert.AreEqual(committed.Envelope!.RevisionTimestampUtcMicroseconds, current.Envelope!.RevisionTimestampUtcMicroseconds);
        Assert.IsGreaterThan(oldRevision, current.Envelope.RevisionTimestampUtcMicroseconds);
        Assert.IsNull(await reader.SearchFirstAsync(p => p.Name == "before", ct));
        await Assert.ThrowsAsync<WriteConflictException<IRemotePerson>>(async () => await reader.SaveAsync(stale, ct));
    }

    // Observe only the physical view supplied to the host. Ordinary operations
    // and writes still go through the provider's real journal and atomic commit.
    private sealed class ObservedViews(IEncodedEnvelopeStore store)
        : IEncodedEnvelopeStore, ICommittedReadSource, IExactBatchJournal
    {
        public EncodedStoreCapabilities Capabilities => store.Capabilities;
        public bool SupportsCommitCursors => true;
        internal Func<EncodedStoreRequest, CancellationToken, Task>? OnRead;
        internal int OpenViews;
        public IEncodedEnvelopeStore TryOpenCommittedRead()
        {
            var view = ((ICommittedReadSource)store).TryOpenCommittedRead()!;
            Interlocked.Increment(ref OpenViews);
            return new Observed(this, view);
        }
        public ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken token = default)
            => store.ExecuteAsync(request, token);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Observed(ObservedViews owner, IEncodedEnvelopeStore view) : IEncodedEnvelopeStore
        {
            public EncodedStoreCapabilities Capabilities => view.Capabilities;
            public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken token = default)
            {
                if (owner.OnRead is { } read) await read(request, token);
                return await view.ExecuteAsync(request, token);
            }
            public async ValueTask DisposeAsync()
            {
                await view.DisposeAsync();
                Interlocked.Decrement(ref owner.OpenViews);
            }
        }
    }

    [TestMethod]
    [DataRow(EncodedStoreCommand.GetMany)]
    [DataRow(EncodedStoreCommand.Changes)]
    public async Task TitanCommittedRead_StalledSearchDoesNotBlockAnotherSearchOrACommit(EncodedStoreCommand pauseAt)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        await using var journal = await OpenTitanAsync();
        var views = new ObservedViews(journal);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, views));
        var options = fixture.Client(host, "admin") with { Limits = new() { MaximumPageItems = 2 } };
        await using var first = OpenUpdating(options);
        await using var second = OpenUpdating(options);
        await using var writer = OpenUpdating(options);
        var rows = await writer.SaveManyAsync(Enumerable.Range(0, 7).Select(i => new RemotePerson { Name = $"row-{i}", Score = i }), ct);
        await first.InitializeAsync(ct);
        Assert.IsNotNull(await second.SearchFirstAsync(p => p.Score == 1, ct));
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        views.OnRead = async (request, token) =>
        {
            // Pause either the cursor observation or the later result fetch.
            // The old snapshot must never rewind a newer published directory.
            if (request.Command == pauseAt && stalled.TrySetResult())
                await resume.Task.WaitAsync(token);
        };
        var prior = first.SearchManyAsync(p => p.Score >= 0, ct).ToListAsync(ct).AsTask();
        try
        {
            await stalled.Task.WaitAsync(ct);
            Assert.AreEqual(7, (await second.SearchManyAsync(p => p.Score >= 0, ct).ToListAsync(ct)).Count);
            rows[5].Score = 55;
            await writer.SaveAsync(rows[5], ct);
            await writer.DeleteAsync(rows[1], ct);
            await writer.SaveAsync(new RemotePerson { Name = "new", Score = 77 }, ct);
            var fresh = await second.SearchManyAsync(p => p.Score >= 0, ct).ToListAsync(ct);
            CollectionAssert.AreEquivalent(new[] { 0, 2, 3, 4, 6, 55, 77 }, fresh.Select(i => i.Score).ToArray());
            Assert.IsFalse(prior.IsCompleted);
        }
        finally { resume.TrySetResult(); }
        CollectionAssert.AreEquivalent(Enumerable.Range(0, 7).ToArray(), (await prior).Select(i => i.Score).ToArray());
        Assert.IsNull(await first.SearchFirstAsync(p => p.Score == 1, ct));
        await host.DisposeAsync();
        Assert.AreEqual(0, Volatile.Read(ref views.OpenViews));
    }

    [TestMethod]
    [DataRow("Titan")]
    [DataRow("Community")]
    [DataRow("SegmentCore")]
    [DataRow("SegmentCore-WAL")]
    [DataRow("Atlas")]
    [DataRow("Atlas-WAL")]
    [DataRow("Orion")]
    public async Task ProviderCommittedRead_IsolatedScopesReuseNeitherCandidatesNorPermissions(string engine)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        await using var fixture = await Fixture.Open(_root);
        await using var journal = await OpenReadProviderAsync(engine);
        var views = new ObservedViews(journal);
        var config = SharedHost(fixture, views, width: 1);
        bool allowed = true;
        await using var host = await TcpStoreHost.StartAsync(config with
        {
            DefaultAccessPolicy = new SubjectDataAccessPolicy(),
            AuthorizeIdentity = (user, alias, required) => config.AuthorizeIdentity!(user, alias, required)
                && (required != EncodedStoreCapabilities.Enumerate || Volatile.Read(ref allowed))
        });
        await TcpAccountClient.CreateAsync(fixture.Client(host, "admin"), "alice", Password, fixture.Credentials("admin"));
        await TcpAccountClient.CreateAsync(fixture.Client(host, "admin"), "bob", Password, fixture.Credentials("admin"));
        await using var alice = OpenUpdating(fixture.Client(host, "alice") with { Limits = new() { MaximumPageItems = 1 } }, false);
        await using var bob = OpenUpdating(fixture.Client(host, "bob") with { Limits = new() { MaximumPageItems = 1 } }, false);
        foreach (var (client, name) in new[] { (alice, "alice"), (bob, "bob") })
            for (int i = 0; i < 3; i++)
                await client.SaveWithExtensionMetadataAsync(new RemotePerson { Name = name, Score = i }, $"row-{i}",
                    null, new EnvelopeWriteCondition(0, ExpectedMissing: true), ct);

        var left = alice.SearchManyAsync(p => p.Score >= 0, ct).ToListAsync(ct).AsTask();
        var right = bob.SearchManyAsync(p => p.Score >= 0, ct).ToListAsync(ct).AsTask();
        await Task.WhenAll(left, right);
        CollectionAssert.AreEqual(new[] { "alice", "alice", "alice" }, (await left).Select(r => r.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "bob", "bob", "bob" }, (await right).Select(r => r.Name).ToArray());
        Assert.AreEqual("alice", (await alice.GetByRecordIdAsync("row-1", ct))!.Name);
        Assert.AreEqual("bob", (await bob.GetByRecordIdAsync("row-1", ct))!.Name);
        views.OnRead = (request, _) =>
        {
            if (request.Command == EncodedStoreCommand.Enumerate) Volatile.Write(ref allowed, false);
            return Task.CompletedTask;
        };
        var denied = await Assert.ThrowsAsync<RemoteStoreException>(async () =>
            await alice.QueryManyAsync(_ => true, ct).ToListAsync(ct));
        Assert.AreEqual(RemoteErrorCode.Unauthorized, denied.Code);
        views.OnRead = null;
        Volatile.Write(ref allowed, true);
        Assert.AreEqual("alice", (await alice.GetByRecordIdAsync("row-1", ct))!.Name);
        await host.DisposeAsync();
        Assert.AreEqual(0, Volatile.Read(ref views.OpenViews));
    }

    [TestMethod]
    public async Task TitanCommittedRead_OlderLeaseCanPlanAfterANewerSearchHasRefreshedTheIndex()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        await using var journal = await OpenTitanAsync();
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, journal));
        var client = fixture.Client(host, "admin");
        await using var writer = OpenUpdating(client);
        var row = await writer.SaveAsync(new RemotePerson { Name = "before", Score = 10 }, ct);
        var key = row.Envelope!.EnvelopeCacheKey;
        var expected = await journal.GetAsync(key, ct);
        Assert.IsNotNull(expected);

        // Open the old lease but delay its first search until a later lease has
        // advanced the reusable directory. The older cursor must trigger a rebuild.
        using var sessions = new TcpRepositorySessions();
        await using var older = await sessions.OpenAsync(client with
        {
            NegotiateCommittedRead = true, NegotiateServerSearch = true,
            RequiredCapabilities = EncodedStoreCapabilities.All
        }, ct);
        Assert.IsTrue(older.SupportsServerSearch);
        row.Name = "after";
        row.Score = 11;
        await writer.SaveAsync(row, ct);
        Assert.AreEqual("after", (await writer.SearchFirstAsync(p => p.Score == 11, ct))!.Name);

        var query = new TcpQueryTranslator<IRemotePerson>().Translate(p => p.Score == 10, false, new(100, 65_536, 2048), null);
        var result = await older.ExecuteAsync(new()
        {
            Command = EncodedStoreCommand.Search, PageSize = 1, Payload = query
        }, ct);
        Assert.IsTrue(result.Found);
        var previous = result.Records!.Single();
        Assert.AreEqual(key, previous.Key);
        CollectionAssert.AreEqual(expected, previous.Payload);
        await older.CompleteAsync(ct);

        Assert.IsNull(await writer.SearchFirstAsync(p => p.Score == 10, ct));
        Assert.AreEqual("after", (await writer.SearchFirstAsync(p => p.Score == 11, ct))!.Name);
    }

    [TestMethod]
    [DataRow("Titan")]
    [DataRow("Community")]
    [DataRow("SegmentCore")]
    [DataRow("SegmentCore-WAL")]
    [DataRow("Atlas")]
    [DataRow("Atlas-WAL")]
    [DataRow("Orion")]
    public async Task ProviderCommittedRead_BatchKeepsOriginalIdsAndOneViewAcrossFrames(string engine)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        await using var journal = await OpenReadProviderAsync(engine);
        var views = new ObservedViews(journal);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, views));
        var options = fixture.Client(host, "admin");
        await using var writer = OpenUpdating(options);
        await using var reader = OpenUpdating(options with { Limits = new() { MaximumBatchItems = 2 } });
        var rows = await writer.SaveManyAsync(Enumerable.Range(0, 4).Select(i =>
            new RemotePerson { Name = $"row-{i}", Score = i }), ct);
        var ids = rows.Select(r => r.Envelope!.EnvelopeCacheKey).ToArray();
        var original = ids.ToArray();
        var lastRevision = rows[3].Envelope!.RevisionTimestampUtcMicroseconds;
        await reader.InitializeAsync(ct);
        var windows = 0;
        views.OnRead = async (request, token) =>
        {
            if (request.Command != EncodedStoreCommand.GetMany) return;
            if (Interlocked.Increment(ref windows) == 2)
            {
                ids[3] = "changed-during-read";
                rows[3].Score = 42;
                await writer.SaveAsync(rows[3], token);
                await writer.DeleteAsync(rows[2], token);
            }
        };
        var before = await reader.GetByRecordIdsAsync(ids, ct);
        views.OnRead = null;
        Assert.IsTrue(windows >= 3);
        CollectionAssert.AreEqual(original, before.Select(r => r!.Envelope!.EnvelopeCacheKey).ToArray());
        Assert.AreEqual(2, before[2]!.Score);
        Assert.AreEqual(3, before[3]!.Score);
        Assert.AreEqual(lastRevision, before[3]!.Envelope!.RevisionTimestampUtcMicroseconds);
        var after = await reader.GetByRecordIdsAsync(original, ct);
        Assert.IsNull(after[2]);
        Assert.AreEqual(42, after[3]!.Score);
        Assert.IsGreaterThan(lastRevision, after[3]!.Envelope!.RevisionTimestampUtcMicroseconds);
    }

    [TestMethod]
    public async Task TitanCommittedRead_ClockAndKeyStayTogetherAcrossSplitAndNewCommit()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        await using var journal = await OpenTitanAsync();
        var views = new ObservedViews(journal);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, views));
        await using var writer = OpenUpdating(fixture.Client(host, "admin"));
        await using var reader = OpenUpdating(fixture.Client(host, "admin"));
        var item = await writer.SaveAsync(new RemotePerson { Name = "before", Score = 1 }, ct);
        var id = item.Envelope!.EnvelopeCacheKey;
        await reader.InitializeAsync(ct);
        var count = 0;
        views.OnRead = async (request, token) =>
        {
            if (request.Command != EncodedStoreCommand.GetMany) return;
            var n = Interlocked.Increment(ref count);
            if (n == 1) throw new RemoteStoreException(RemoteErrorCode.LimitExceeded, "Split the pair.");
            if (n == 3)
            {
                item.Score = 2;
                await writer.SaveAsync(item, token);
            }
        };
        Assert.AreEqual(1, (await reader.GetByRecordIdAsync(id, ct))!.Score);
        Assert.AreEqual(3, count);
        views.OnRead = null;
        Assert.AreEqual(2, (await reader.GetByRecordIdAsync(id, ct))!.Score);
    }

    [TestMethod]
    [DataRow(EncodedStoreCommand.ReserveRevisions)]
    [DataRow(EncodedStoreCommand.Put)]
    [DataRow(EncodedStoreCommand.Delete)]
    [DataRow(EncodedStoreCommand.Checkpoint)]
    public async Task TitanCommittedRead_ReadLeaseRejectsMutationEvenForWritablePrincipal(EncodedStoreCommand command)
    {
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        await using var journal = await OpenTitanAsync();
        var views = new ObservedViews(journal);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, views));
        await journal.PutAsync("original", [7]);
        using var sessions = new TcpRepositorySessions();
        var options = fixture.Client(host, "admin") with
        {
            NegotiateCommittedRead = true, RequiredCapabilities = EncodedStoreCapabilities.All
        };
        await using var session = await sessions.OpenAsync(options, default);
        CollectionAssert.AreEqual(new byte[] { 7 }, await session.GetAsync("original"));
        Assert.AreEqual(1, Volatile.Read(ref views.OpenViews));
        var request = command switch
        {
            EncodedStoreCommand.ReserveRevisions => new EncodedStoreRequest { Command = command, PageSize = 1 },
            EncodedStoreCommand.Put => new() { Command = command, Key = "original", Payload = [9] },
            EncodedStoreCommand.Delete => new() { Command = command, Key = "original" },
            _ => new() { Command = command }
        };
        await Assert.ThrowsAsync<IOException>(async () => await session.ExecuteAsync(request));
        CollectionAssert.AreEqual(new byte[] { 7 }, await journal.GetAsync("original"));
        Assert.IsNull(await journal.GetAsync(RepositoryRevisionStore.ClockKey));
    }
}
