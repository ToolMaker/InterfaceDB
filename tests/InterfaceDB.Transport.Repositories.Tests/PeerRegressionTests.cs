// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Claims;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Networking.Tcp.Managed;
using InterfaceDB.Networking.Tcp.Peers;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Peers;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp.Managed;

public sealed partial class PeerReplicatedRepositoryTests
{
    private sealed class InconsistentClaims(string claim, int occurrences) : IAccessTokenValidator
    {
        public ValueTask<AuthenticatedIdentity> ValidateAsync(string token, CancellationToken cancellationToken = default)
        {
            var identity = new ClaimsIdentity("custom");
            foreach (var name in new[] { "iss", "sub" })
                for (int i = 0; i < (name == claim ? occurrences : 1); i++)
                    identity.AddClaim(new(name, name == "iss" ? Issuer : "reader"));
            return ValueTask.FromResult(new AuthenticatedIdentity(new ClaimsPrincipal(identity), DateTimeOffset.UtcNow.AddMinutes(1), Issuer));
        }
    }

    [TestMethod]
    [DataRow("iss", 0)]
    [DataRow("sub", 0)]
    [DataRow("iss", 2)]
    [DataRow("sub", 2)]
    public async Task Regression_RelayRequiresOneSubjectAndIssuer(string claim, int occurrences)
    {
        await using var ledger = new FilePeerSequenceLedger(Path.Combine(_root, "ledger"));
        await using var host = await TcpPeerRelayHost.StartAsync(new()
        {
            ListenEndPoint = new(System.Net.IPAddress.Loopback, 0), ServerCertificate = _certificates.Server,
            TokenValidator = new InconsistentClaims(claim, occurrences), AuthorizeIdentity = (_, _, _) => true,
            Limits = Limits, Datasets = [new("entries", Manifest(false), ledger)]
        });
        var factory = new TcpPeerConnectionFactory(Options(host.LocalEndPoint.Port, false), Issuer, "reader", Limits);
        var error = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() =>
            factory.ConnectAsync((_, _) => ValueTask.FromResult(new PeerMessage { Records = [] })).AsTask());
        Assert.AreEqual(PeerError.Unauthorized, error.Error);
    }

    private sealed class PeerKeys : IKeyProvider
    {
        private readonly byte[] _key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        public ReadOnlyMemory<byte> GetCurrentKey() => _key;
    }

    private sealed class PublicationFault : IFilePublication
    {
        internal bool FailAfterReplace;
        internal bool FailOnFlush;

        public void FlushFile(Microsoft.Win32.SafeHandles.SafeFileHandle file)
        {
            if (FailOnFlush) throw new IOException("Test flush failure.");
            PlatformFilePublication.Instance.FlushFile(file);
        }

        public void Replace(string stagedPath, string destinationPath)
        {
            PlatformFilePublication.Instance.Replace(stagedPath, destinationPath);
            if (FailAfterReplace) throw new IOException("Test publication failure.");
        }
        public void Delete(string path) => PlatformFilePublication.Instance.Delete(path);
        public void FlushDirectory(string path) => PlatformFilePublication.Instance.FlushDirectory(path);
    }

    [TestMethod]
    public async Task PeerInitializationWaitsForTheScopeBarrierAndCanBeRetried()
    {
        var path = Path.Combine(_root, "scope-barrier");
        var fault = new PublicationFault { FailOnFlush = true };
        await using var journal = new FilePeerJournal(path, Limits, new() { Publication = fault });
        await Assert.ThrowsExactlyAsync<IOException>(() => journal.InitializeAsync("test").AsTask());
        Assert.IsFalse(File.Exists(Path.Combine(path, ".scope")));
        fault.FailOnFlush = false;
        await journal.InitializeAsync("test");
        Assert.IsTrue(File.Exists(Path.Combine(path, ".scope")));
    }

    [TestMethod]
    public async Task AccountReceiptUsesTheSameBarrierAndDoesNotPublishAFailedWrite()
    {
        var path = Path.Combine(_root, "receipt.json");
        var fault = new PublicationFault();
        var store = new FileManagedSetupReceiptStore(path, fault).ForAccount("account");
        await store.WriteAsync("scope", "first");
        fault.FailOnFlush = true;
        await Assert.ThrowsExactlyAsync<IOException>(() => store.WriteAsync("scope", "second").AsTask());
        Assert.AreEqual("first", await store.ReadAsync("scope"));
        Assert.AreEqual(0, Directory.GetFiles(path + ".accounts", "*.tmp").Length);
        fault.FailOnFlush = false;
        await store.WriteAsync("scope", "third");
        Assert.AreEqual("third", await store.ReadAsync("scope"));
    }

    [TestMethod]
    public async Task Regression_EncryptedPeerStateRecoversAssignmentsAcrossBlocksAndRejectsWrongKey()
    {
        var path = Path.Combine(_root, "blocks");
        const string principal = "opaque-test-principal";
        var fault = new PublicationFault();
        var options = new PeerFileOptions { MetadataEncryptor = new AesGcmEncryptor(new PeerKeys()), Publication = fault };
        var first = Header("private-record", 0);
        await using (var initial = new FilePeerSequenceLedger(path, 128, options, incremental: true))
        {
            await initial.InitializeAsync("test");
            fault.FailAfterReplace = true;
            await Assert.ThrowsExactlyAsync<IOException>(() => initial.AllocateAsync(first, principal).AsTask());
            fault.FailAfterReplace = false;
            await initial.InitializeAsync("test");
            Assert.AreEqual(1L, (await initial.AllocateAsync(first, principal)).Sequence);
            for (var i = 2; i <= 68; i++)
                Assert.AreEqual((long)i, (await initial.AllocateAsync(Header("key-" + i, 0), principal)).Sequence);
        }

        var files = Directory.GetFiles(path, "*.allocations");
        Assert.HasCount(3, files);
        foreach (var file in files)
            Assert.IsFalse(System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file)).Contains(principal));
        await using (var legacy = new FilePeerSequenceLedger(path))
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => legacy.InitializeAsync("test").AsTask());
        await using (var wrong = new FilePeerSequenceLedger(path, 128, new() { MetadataEncryptor = new AesGcmEncryptor(new PeerKeys()) }, true))
            await Assert.ThrowsAsync<System.Security.Cryptography.CryptographicException>(() => wrong.InitializeAsync("test").AsTask());

        await using var ledger = new FilePeerSequenceLedger(path, 128, options, true);
        await ledger.InitializeAsync("test");
        Assert.HasCount(68, await ledger.SnapshotAsync());
        Assert.AreEqual(1L, (await ledger.AllocateAsync(first, principal)).Sequence);
        await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => ledger.AllocateAsync(first, "other").AsTask());
        Assert.AreEqual(69L, (await ledger.AllocateAsync(Header("next", 0), principal)).Sequence);
    }

    private sealed class CountingOutput : MemoryStream
    {
        public int Calls { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Calls++;
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    [TestMethod]
    [DataRow(-1, 1)]
    [DataRow(0, 1)]
    [DataRow(16_384, 1)]
    [DataRow(16_385, 2)]
    public async Task Regression_PeerFramePreservesPayloadAndCoalescesSmallWrites(int size, int writes)
    {
        using var stream = new CountingOutput();
        var payload = size < 0 ? null : Enumerable.Range(0, size).Select(i => (byte)i).ToArray();
        await PeerFrameCodec.WriteAsync(stream, new PeerMessage { Command = PeerCommand.Apply, Payload = payload }, Limits, default);
        Assert.AreEqual(writes, stream.Calls);
        stream.Position = 0;
        var value = await PeerFrameCodec.ReadAsync(stream, Limits, default);
        if (payload is null) Assert.IsNull(value.Payload);
        else CollectionAssert.AreEqual(payload, value.Payload);
    }

    private sealed class ReviewCountingMapper : IResilientEntityMapper<IPeerItem>
    {
        private readonly Mapper _mapper = new();
        public int Calls;
        public string GetStorageKey(IPeerItem entity) { Interlocked.Increment(ref Calls); return _mapper.GetStorageKey(entity); }
        public Action? BeforeCopy;
        public IPeerItem CreateDetachedCopy(IPeerItem entity)
        {
            Interlocked.Exchange(ref BeforeCopy, null)?.Invoke();
            return _mapper.CreateDetachedCopy(entity);
        }
        public void CopyValues(IPeerItem source, IPeerItem target) => _mapper.CopyValues(source, target);
    }
    [TestMethod]
    public async Task Peer_OverlappingLocalPublicationCannotHideAnUnownedRecord()
    {
        var mapper = new ReviewCountingMapper();
        await using var client = Client("owner", FreePort(), "segment", false, offline: true, mapper: mapper);
        var peer = client.Repository;
        await peer.InitializeAsync();
        var local = client.Provider.GetRequiredKeyedService<IRepository<IPeerItem>>("local");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        mapper.BeforeCopy = () =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
        };
        var saving = Task.Run(async () => await peer.SaveAsync(new PeerItem { Key = "owned" }));
        try
        {
            await Task.WhenAny(entered.Task, saving).WaitAsync(TimeSpan.FromSeconds(15));
            if (saving.IsCompleted) await saving;
            await local.SaveAsync(new PeerItem { Key = "outside", Text = "original" });
        }
        finally { release.Set(); }
        await saving;
        await Assert.ThrowsExactlyAsync<PeerProtocolException>(async () =>
            await peer.SaveAsync(new PeerItem { Key = "outside", Text = "replacement" }));
        Assert.AreEqual("original", (await local.QuerySingleAsync(row => row.Key == "outside")).Text);
        Assert.AreEqual(1, peer.Synchronization.PendingRecords);
    }

    [TestMethod]
    [DataRow(16)]
    [DataRow(32)]
    [DataRow(64)]
    public async Task Regression_PeerReopen(int n)
    {
        int port = FreePort();
        await using (var seed = Client("a", port, "segment", false, offline: true))
        {
            for (int i = 0; i < n; i++) await seed.Repository.SaveAsync(new PeerItem { Key = "p" + i, Text = "text" + i });
        }
        var services = new ServiceCollection();
        var serializer = new CountingSerializer(false);
        services.AddKeyedSingleton<IObjectSerializer<IPeerItem>>("local", serializer);
        var config = new Config(Path.Combine(_root, "a", "data"), "segment");
        services.AddSegmentCoreRepository(config, runtimeTypeAllowlist: new(typeof(PeerItem)));
        var controlled = new ControlledFactory(new TcpPeerConnectionFactory(Options(port, false), Issuer, "reader", Limits)) { Offline = true };
        var mapper = new ReviewCountingMapper();
        services.AddPeerReplicatedRepository("peer", "local", Path.Combine(_root, "a", "journal"), "entries", "1.0.0", mapper, controlled, Limits);
        await using var provider = services.BuildServiceProvider();
        var reopened = provider.GetRequiredKeyedService<PeerReplicatedRepository<IPeerItem>>("peer");
        await reopened.InitializeAsync();
        Assert.IsTrue(mapper.Calls <= n * 2, $"Repeated inventory scans: {mapper.Calls} calls for {n} records");
        Assert.AreEqual(n, await Count(reopened));
    }

    [TestMethod]
    public async Task Regression_JournalRetry()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Requires enforced OS file sharing.");
        var root = Path.Combine(_root, "journal");
        await using (var seed = new FilePeerJournal(root, Limits))
        {
            await seed.InitializeAsync("scope");
            foreach (var id in new[] { "one", "two", "three" })
                await seed.PutAsync(new PeerJournalEntry(id, null, new PeerRecord(Header(id, 0), [1])));
        }
        var files = Directory.EnumerateFiles(root, "*.record").ToArray();
        Assert.HasCount(3, files);
        await using (var journal = new FilePeerJournal(root, Limits))
        {
            using (var blocked = new FileStream(files[^1], FileMode.Open, FileAccess.Read, FileShare.None))
                await Assert.ThrowsAsync<IOException>(() => journal.InitializeAsync("scope").AsTask());
            await journal.InitializeAsync("scope");
            Assert.HasCount(3, await journal.ReadAsync());
        }
    }
    [TestMethod]
    public async Task Regression_RegistrationRetry()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Requires enforced OS file sharing.");
        var root = Path.Combine(_root, "registrations");
        var options = Enumerable.Range(1, 3).Select(_ => new PeerRegistrationOptions { RegistrationId = Guid.NewGuid() }).ToArray();
        await using (var seed = new FilePeerRegistrationLedger(root))
        {
            await seed.InitializeAsync("scope");
            foreach (var x in options) await seed.GetOrCreateAsync(x, "test-user", 12);
        }
        var files = Directory.EnumerateFiles(root, "*.registration").ToArray();
        Assert.HasCount(3, files);
        await using var ledger = new FilePeerRegistrationLedger(root);
        using (var blocked = new FileStream(files[^1], FileMode.Open, FileAccess.Read, FileShare.None))
            await Assert.ThrowsAsync<IOException>(() => ledger.InitializeAsync("scope").AsTask());
        await ledger.InitializeAsync("scope");
        foreach (var x in options) Assert.AreEqual(12L, (await ledger.GetOrCreateAsync(x, "test-user", 99)).JoinedThrough);
    }
}
