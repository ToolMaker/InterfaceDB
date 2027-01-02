// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp.Managed;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Security.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Benchmarks.Memory;

internal static partial class NativeComparison
{
    // A single-version fixture provider for the signed setup. Independent device roots and
    // sessions, real change subscriptions and one durable local backing file set per device.
    private sealed class ResidentCopy(bool reuse) : IManagedLocalRepositoryProvider<IIndexed>
    {
        public string Id => "memory-segment";
        public string GetVersionDirectory(ManagedProviderContext<IIndexed> ctx) =>
            Path.Combine(ctx.Root, ".segment-core", ctx.Model.Manifest.ContractVersion);

        public void Register(IServiceCollection services, ManagedProviderContext<IIndexed> ctx)
        {
            var policy = ctx.Model.StoragePolicy with
            {
                UsePersistentSearchIndexCatalog = false,
                DurabilityMode = StorageDurabilityMode.Durable,
                RepositoryNotifications = new()
            };
            var disk = new Config<IIndexed>(ctx.Root, policy, ObjectCardinality: StorageObjectCardinality.Multiple);
            services.AddSegmentCoreRepository(disk, runtimeTypeAllowlist: ctx.Model.RuntimeTypes);
            var options = new InterfaceDB.Repositories.Adapters.Memory.MemoryRepositoryOptions
            {
                Mode = MemoryWriteMode.WriteThrough, BackingRepositories = [disk.EnvelopeDICacheKey]
            };
            if (reuse) policy = policy with { ObjectCacheMode = StorageObjectCacheMode.StrongObject };
            services.AddMemoryRepository<IIndexed>(ctx.Configure(ContractRepositoryType.Memory),
                reuse ? Targets.EnableScalarSnapshots(options) : options, policy, runtimeTypeAllowlist: ctx.Model.RuntimeTypes);
        }

        public ValueTask MigrateAsync(ManagedProviderContext<IIndexed> previous, ManagedProviderContext<IIndexed> selected,
            IServiceProvider target, CancellationToken cancellationToken) =>
            throw new NotSupportedException("This benchmark provides one version.");
    }

    private static async Task ComparePeers(string root, string output, IIndexed[] expected, AccountIdentity account,
        TcpRepositoryOptions<IIndexed> client, ManagedClientSetup setup, RSA signing, Func<int> credentialCount,
        bool reuse, CancellationToken ct)
    {
        LocalRemoteRepository<IIndexed> Open(string device, ActiveSession session)
        {
            var options = client with { Connection = client.Connection with { AccountSession = session } };
            var authority = new TcpManagedSetupAuthority(options.Connection, setup.Name, setup.Manifest.ContractIdentity,
                new RsaManagedSetupVerifier(signing.ExportSubjectPublicKeyInfo()),
                new FileManagedSetupReceiptStore(Path.Combine(root, device + "-approval.json")));
            return LocalRemoteRepositoryFactory.CreateFromServer(authority,
                [ManagedRepositoryModel<IIndexed>.FromTcp(options)], [new ResidentCopy(reuse)],
                Path.Combine(root, device), "benchmark", new ItemCopies(), retryDelay: TimeSpan.FromMilliseconds(100));
        }
        var sessionA = new ActiveSession(account);
        var sessionB = new ActiveSession(account);
        await using var first = Open("device-a", sessionA);
        await using var second = Open("device-b", sessionB);
        var series = new Series("TwoLocalFirst", expected.Length) { ScalarSnapshots = reuse };
        var events = Channel.CreateBounded<bool>(1);
        await using var subscription = second.SubscribeChanges(() =>
        {
            events.Writer.TryWrite(true);
            return ValueTask.CompletedTask;
        }, ct);
        await subscription.Ready.WaitAsync(ct);
        var start = Stopwatch.GetTimestamp();
        using var ready = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ready.CancelAfter(TimeSpan.FromMinutes(3));
        await first.InitializeAsync(ready.Token);
        await second.InitializeAsync(ready.Token);
        while (first.Connection.State != RepositoryConnectionState.Online || second.Connection.State != RepositoryConnectionState.Online)
            await Task.Delay(10, ready.Token);
        series.SetupMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var oracle = expected.ToDictionary(x => x.Id, x => x.Values());
        foreach (var db in new[] { first, second })
            Data.CheckSet(await db.QueryManyAsync(_ => true, ct).ToArrayAsync(ct), oracle);
        var retained = (await second.QueryFirstByStorageKeyAsync(expected[0].Id, ct))!;
        retained.Note = "unsaved";
        Data.Check(await second.QueryFirstByStorageKeyAsync(expected[0].Id, ct), expected[0]);
        int previous = credentialCount();
        int checks = Volatile.Read(ref sessionB.Checks);
        var reads = new double[24];
        start = Stopwatch.GetTimestamp();
        for (int i = 0; i < reads.Length; i++)
        {
            var item = expected[(i * 197 + 31) % expected.Length];
            long one = Stopwatch.GetTimestamp();
            var hit = await second.QueryFirstByStorageKeyAsync(item.Id, ct);
            reads[i] = Stopwatch.GetElapsedTime(one).TotalMicroseconds;
            Data.Check(hit, item);
        }
        series.Record("logical-key", reads, reads.Length, Stopwatch.GetElapsedTime(start).TotalMilliseconds, 0);
        int callbacks = credentialCount() - previous;
        int sessionChecks = Volatile.Read(ref sessionB.Checks) - checks;
        if (sessionChecks < reads.Length) throw new InvalidDataException("Missing local account checks.");
        var writes = new double[12];
        var observed = new double[writes.Length];
        for (int i = -1; i < writes.Length; i++)
        {
            var value = expected[i + 1];
            var edit = await first.QueryFirstByStorageKeyAsync(value.Id, ct) ?? throw new InvalidDataException();
            edit.Version++;
            edit.Note += " edited";
            value.Version++;
            value.Note += " edited";
            while (events.Reader.TryRead(out _)) { }
            long mark = Stopwatch.GetTimestamp();
            var saved = await first.SaveAsync(edit, ct);
            double ack = Stopwatch.GetElapsedTime(mark).TotalMicroseconds;
            Data.Check(saved, value);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            for (;;)
            {
                // Query only after an actual notification. Never refresh by timer or manual sync.
                await events.Reader.ReadAsync(limit.Token);
                var copy = await second.QueryFirstByStorageKeyAsync(value.Id, limit.Token);
                if (copy?.Version != value.Version) continue;
                Data.Check(copy, value);
                break;
            }
            if (i < 0) continue;
            writes[i] = ack;
            observed[i] = Stopwatch.GetElapsedTime(mark).TotalMicroseconds;
        }
        series.Record("local-save", writes, writes.Length, writes.Sum() / 1000, 0);
        series.Record("peer-visible", observed, observed.Length, observed.Sum() / 1000, 0);
        await using (var verify = new TcpRepository<IIndexed>(client))
            Data.CheckSet(await verify.QueryManyAsync(_ => true, ct).ToArrayAsync(ct), oracle);
        Volatile.Write(ref sessionB.Current, null);
        try
        {
            await second.QueryFirstByStorageKeyAsync(expected[0].Id, ct);
            throw new InvalidOperationException("Peer still accessible after sign-out.");
        }
        catch (UnauthorizedAccessException) { }
        Data.Check(await first.QueryFirstByStorageKeyAsync(expected[0].Id, ct), expected[0]);
        series.Verified = expected.Length * 3 + reads.Length + writes.Length;
        series.Save(output);
        await using var report = new FileStream(Path.Combine(output, "peer-checks.txt"), FileMode.CreateNew);
        await JsonSerializer.SerializeAsync(report, new { ReadCredentialCallbacks = callbacks, ReadAccountChecks = sessionChecks, LogoutDenied = true,
            OtherSessionStillUsable = true, UpdatesObserved = observed.Length }, cancellationToken: ct);
    }
}
