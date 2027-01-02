// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    [TestMethod]
    [DoNotParallelize]
    public async Task Pipeline_WarmReplacementOverlapsTwoControlsButNeverAnInsertOrBatch()
    {
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        await using var host = await TcpStoreHost.StartAsync(SharedHost(fixture, fixture.Data));
        await using var db = OpenUpdating(fixture.Client(host, "admin"));
        var current = await db.SaveAsync(new RemotePerson { Name = "original", Score = 1 });
        current = await db.SaveAsync(current); // Materialize the server key directory after first insert.
        current.Score = 10;
        using var trace = new PhaseListener();
        var updated = await db.SaveAsync(current);
        var events = trace.Events.ToArray();
        var waits = events.Where(e => e.EventName == "ReplyWait").Select(e =>
            ((long)e.Payload![0]!, (long)e.Payload![1]!)).ToArray();
        string observed = string.Join(", ", waits);
        Assert.AreEqual(1, waits.Count(w => w == ((long)EncodedStoreCommand.ReserveRevisions, 0L)), observed);
        Assert.AreEqual(1, waits.Count(w => w == (TcpPhaseTrace.Release, 0L)), observed);
        Assert.AreEqual(1, waits.Count(w => w == ((long)EncodedStoreCommand.ApplyBatch, 1L)), observed);
        Assert.AreEqual(2, events.Count(e => e.EventName == "FrameWrite" &&
            (long)e.Payload![0]! == (long)WireMessageKind.Request && (long)e.Payload[1]! == 2));
        foreach (var name in new[] { "UpdatePreparation", "UpdateQueue", "UpdateDispatch", "HistoryCommit", "HistoryRead" })
            Assert.IsTrue(events.Any(e => e.EventName == name), name);
        var saved = await db.GetByRecordIdAsync(updated.Envelope!.EnvelopeCacheKey);
        Assert.AreEqual(10, saved!.Score);
        Assert.AreEqual(updated.Envelope.RevisionTimestampUtcMicroseconds, saved.Envelope!.RevisionTimestampUtcMicroseconds);
        trace.Events.Clear();
        await db.SaveAsync(new RemotePerson { Name = "next", Score = 3 });
        await db.SaveManyAsync([new RemotePerson { Name = "a" }, new RemotePerson { Name = "b" }]);
        Assert.IsFalse(trace.Events.Any(e => e.EventName == "FrameWrite" &&
            (long)e.Payload![0]! == (long)WireMessageKind.Request && (long)e.Payload[1]! > 1));
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task Pipeline_ReservationDenialIsPreservedAndDoesNotCommitOrContaminateNextLease()
    {
        await using var fixture = await Fixture.Open(_root, DatabaseAccountMode.SingleAccount);
        var journal = new UpdateJournal(fixture.Data);
        var config = SharedHost(fixture, journal);
        var deny = false;
        const EncodedStoreCapabilities grant = EncodedStoreCapabilities.ReserveRevisions | EncodedStoreCapabilities.Write;
        await using var host = await TcpStoreHost.StartAsync(config with
        {
            AuthorizeIdentity = (user, alias, required) => config.AuthorizeIdentity!(user, alias, required)
                && (required != grant || !Volatile.Read(ref deny))
        });
        await using var db = OpenUpdating(fixture.Client(host, "admin"));
        var current = await db.SaveAsync(new RemotePerson { Name = "original" });
        current = await db.SaveAsync(current);
        var key = current.Envelope!.EnvelopeCacheKey;
        journal.Attempts.Clear();
        current.Name = "edit";
        using var trace = new PhaseListener();
        Volatile.Write(ref deny, true);
        var error = await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () => await db.SaveAsync(current));
        Assert.AreEqual(RemoteErrorCode.Unauthorized, error.Code);
        Assert.AreEqual(0, journal.Attempts.Count);
        Assert.IsTrue(trace.Events.Any(e => e.EventName == "ReplyWait" &&
            (long)e.Payload![0]! == (long)EncodedStoreCommand.ReserveRevisions && (long)e.Payload[1]! == 0));
        Volatile.Write(ref deny, false);
        Assert.AreEqual("original", (await db.GetByRecordIdAsync(key))!.Name);
        await db.SaveAsync(current);
        Assert.HasCount(1, journal.Attempts);
        Assert.AreEqual("edit", (await db.GetByRecordIdAsync(key))!.Name);
    }

    [TestMethod]
    public void Pipeline_MustClaimExactlyOneOrdinaryRevisionAndMatchTheAdmittedKey()
    {
        var pipeline = new TcpEncodedEnvelopeStore.UpdatePipeline("key");
        var read = new EncodedStoreRequest
            { Command = EncodedStoreCommand.GetMany, Keys = [RepositoryRevisionStore.ClockKey, "key"] };
        var apply = new EncodedStoreRequest
            { Command = EncodedStoreCommand.ApplyBatch, Mutations = [new("key", [1])], UpdateHeadroom = 0 };
        Assert.IsTrue(pipeline.CanReserveWith(read));
        Assert.IsFalse(pipeline.CanReserveWith(read with { Keys = [RepositoryRevisionStore.ClockKey, "someone-else"] }));
        Assert.IsFalse(pipeline.CanReleaseWith(apply));
        var reservation = TcpEncodedEnvelopeStore.UpdatePipeline.SingleRevision;
        var denied = new WireMessage { Kind = WireMessageKind.Response, CorrelationId = 4, Error = RemoteErrorCode.LimitExceeded };
        var limits = new TransportLimits();
        var grant = TcpEncodedEnvelopeStore.ValidateReply(denied, 4, reservation, false, limits);
        pipeline.Remember(grant);
        Assert.IsTrue(pipeline.HasUnclaimedReservation);
        Assert.IsFalse(pipeline.CanReserveWith(read));
        Assert.Throws<InvalidOperationException>(() => pipeline.Take(reservation with { PageSize = 2 }));
        Assert.Throws<InvalidOperationException>(() => pipeline.Take(reservation with { Payload = new byte[8] }));
        Assert.Throws<InvalidOperationException>(() => pipeline.Take(apply));
        Assert.AreSame(denied, pipeline.Take(reservation));
        Assert.IsFalse(pipeline.HasUnclaimedReservation);
        Assert.IsFalse(pipeline.CanReleaseWith(apply with { Mutations = [new("other", [1])] }));
        Assert.IsFalse(pipeline.CanReleaseWith(apply with { Mutations = [new("key", [1]), new("other", [2])] }));
        Assert.Throws<EndOfStreamException>(() => TcpEncodedEnvelopeStore.ValidateReply(null, 4, reservation, false, limits));
        Assert.AreEqual(RemoteErrorCode.ProtocolError, Assert.Throws<RemoteStoreException>(() =>
            TcpEncodedEnvelopeStore.ValidateReply(denied, 5, reservation, false, limits)).Code);
        Assert.Throws<RemoteStoreException>(() => TcpEncodedEnvelopeStore.ValidateReply(
            denied with { Error = RemoteErrorCode.None, Response = new() { Payload = new byte[16] } }, 4, reservation, false, limits));
    }

    [TestMethod]
    public async Task Pipeline_CoupledFramesRetainIndependentLengthsChecksAndCorrelations()
    {
        var limits = new TransportLimits();
        var read = new WireMessage { Kind = WireMessageKind.Request, CorrelationId = 3, TimeoutMilliseconds = 1000,
            Request = new() { Command = EncodedStoreCommand.GetMany, Keys = [RepositoryRevisionStore.ClockKey, new string('é', 310)] } };
        var next = read with { CorrelationId = 4, Request = TcpEncodedEnvelopeStore.UpdatePipeline.SingleRevision };
        using var frame = TransportFrameCodec.RentRequestWithControl(read, next, limits);
        using var stream = new MemoryStream(frame.Memory.ToArray());
        var first = await TransportFrameCodec.ReadAsync(stream, limits);
        Assert.AreEqual(3L, first!.CorrelationId);
        CollectionAssert.AreEqual(read.Request.Keys, first.Request!.Keys);
        Assert.AreEqual(next, await TransportFrameCodec.ReadAsync(stream, limits));
        Assert.IsNull(await TransportFrameCodec.ReadAsync(stream, limits));
    }

    // Exercise the real client on a TLS stream. Hold each response until the
    // corresponding control frame has arrived, so a sequential implementation
    // can't accidentally pass a test of the pipeline.
    [TestMethod]
    [DataRow("unclaimed")]
    [DataRow("lost-commit")]
    [DataRow("wrong-commit")]
    [DataRow("lost-release")]
    [DataRow("wrong-release")]
    [DataRow("split")]
    public async Task Pipeline_OnlyTheMatchingCommitReceiptDecidesTheSave(string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        using var certificates = new TestCertificates();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpStoreClientOptions
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, TargetHost = "localhost",
            StoreAlias = "people", Manifest = TcpRepositoryTests.Manifest(),
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, UseConnectionLogin = true,
            CredentialsProvider = new UsernamePasswordCredentialsProvider("alice", _ => ValueTask.FromResult(Password)),
            ExpectedAccountIdentity = new("trusted", "alice"), ExpectedScopeIdentity = DataAccessScope.Unrestricted.Identity,
            ServerCertificateValidation = certificates.ValidateServer, RequiredCapabilities = BatchCommitReceipt.Required,
            NegotiateKeyedReads = true, NegotiateConcurrentUpdates = true, PrepareUpdateKey = () => "one"
        };
        var limits = client.Limits;
        var lookup = new EncodedStoreRequest
            { Command = EncodedStoreCommand.GetMany, Keys = [RepositoryRevisionStore.ClockKey, "one"] };
        var apply = new EncodedStoreRequest
            { Command = EncodedStoreCommand.ApplyBatch, Mutations = [new("one", [9])], UpdateHeadroom = 0 };
        var grant = new byte[16];
        grant[0] = grant[8] = 7;
        var serving = ServeAsync();
        RepositoryTransport? parked = null;
        void Park(RepositoryTransport stream, TimeSpan _) => parked = stream;
        try
        {
            await using (ITcpRepositoryLease warm = await TcpEncodedEnvelopeStore.OpenRepositoryLeaseAsync(client, null, Park, token))
                await warm.CompleteAsync(token);
            Assert.IsNotNull(parked);
            var connection = parked;
            parked = null;
            await using (ITcpRepositoryLease lease = await TcpEncodedEnvelopeStore.OpenRepositoryLeaseAsync(client, connection, Park, token))
            {
                if (scenario == "split")
                {
                    var error = await Assert.ThrowsExactlyAsync<RemoteStoreException>(
                        async () => await lease.ExecuteAsync(lookup, token));
                    Assert.AreEqual(RemoteErrorCode.LimitExceeded, error.Code);
                    foreach (var key in lookup.Keys!)
                        await lease.ExecuteAsync(lookup with { Keys = [key] }, token);
                }
                else await lease.ExecuteAsync(lookup, token);

                if (scenario != "unclaimed")
                {
                    var reply = await lease.ExecuteAsync(TcpEncodedEnvelopeStore.UpdatePipeline.SingleRevision, token);
                    CollectionAssert.AreEqual(grant, reply.Payload);
                    if (scenario is "lost-commit" or "wrong-commit")
                        await Assert.ThrowsExactlyAsync<RemoteCommitOutcomeUnknownException>(
                            async () => await lease.ExecuteAsync(apply, token));
                    else Assert.AreEqual(1, (await lease.ExecuteAsync(apply, token)).AffectedCount);
                }
                await lease.CompleteAsync(token);
            }
            await serving.WaitAsync(token);
            Assert.AreEqual(scenario == "split", parked is not null, "Only a matching release can park the stream.");
            Assert.IsFalse(listener.Pending(), "An uncertain write must never be retried.");
        }
        finally { parked?.Dispose(); }

        async Task ServeAsync()
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            using var tls = new SslStream(peer.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificates.Server, ApplicationProtocols = RepositoryLeaseProtocol.Offer(true)
            }, token);
            async Task<WireMessage?> Read() => await TransportFrameCodec.ReadAsync(tls, limits, token);
            async Task Send(WireMessage message) => await TransportFrameCodec.WriteAsync(tls, message, limits, token);
            async Task Respond(long id, EncodedStoreResponse response) => await Send(new()
                { Kind = WireMessageKind.Response, CorrelationId = id, Response = response });
            for (int i = 0; i <= 1; i++)
            {
                var hello = await Read();
                Assert.IsNotNull(hello);
                Assert.AreEqual(i == 1, hello.Features.HasFlag(RepositoryFeatures.ConcurrentUpdate));
                Assert.AreEqual(i == 1 ? "one" : null, hello.UpdateKey);
                await Send(new()
                {
                    Kind = WireMessageKind.HelloResult, CorrelationId = 1,
                    AuthenticationMode = TcpStoreAuthenticationMode.Provider, Features = hello.Features,
                    ScopeIdentity = client.ExpectedScopeIdentity, Manifest = hello.Manifest, Limits = limits,
                    AccessToken = System.Text.Json.JsonSerializer.Serialize(client.ExpectedAccountIdentity),
                    Capabilities = hello.Capabilities
                });
                if (i != 0) break;
                Assert.AreEqual(RepositoryLeaseProtocol.Release(2), await Read());
                await Send(RepositoryLeaseProtocol.Released(2, 10_000));
            }
            var query = await Read();
            var reserve = await Read();
            Assert.AreEqual(EncodedStoreCommand.GetMany, query?.Request?.Command);
            Assert.AreEqual(TcpEncodedEnvelopeStore.UpdatePipeline.SingleRevision, reserve?.Request);
            long id = 4;
            if (scenario == "split")
                await Send(new() { Kind = WireMessageKind.Response, CorrelationId = 2, Error = RemoteErrorCode.LimitExceeded });
            else await Respond(2, new() { Records = [new("one", [1])] });
            await Respond(3, new() { Payload = grant });
            if (scenario == "unclaimed")
            {
                Assert.IsNull(await Read());
                return;
            }
            if (scenario == "split")
                foreach (var key in lookup.Keys!)
                {
                    var split = await Read();
                    Assert.AreEqual(key, split?.Request?.Keys?.Single());
                    await Respond(id++, new() { Records = [new(key, [1])] });
                }
            var mutation = await Read();
            Assert.AreEqual(EncodedStoreCommand.ApplyBatch, mutation?.Request?.Command);
            Assert.AreEqual(id, mutation!.CorrelationId);
            Assert.AreEqual(RepositoryLeaseProtocol.Release(id + 1), await Read());
            if (scenario == "lost-commit") return;
            await Respond(scenario == "wrong-commit" ? id + 1 : id, new() { AffectedCount = 1 });
            if (scenario is "wrong-commit" or "lost-release") return;
            await Send(RepositoryLeaseProtocol.Released(scenario == "wrong-release" ? id : id + 1, 5000));
        }
    }
}
