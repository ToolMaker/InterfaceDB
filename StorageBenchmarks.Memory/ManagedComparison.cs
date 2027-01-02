// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Managed;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Development.Benchmarks.Memory;

internal static partial class NativeComparison
{
    private sealed class ActiveSession(AccountIdentity account) : IClientAccountSession
    {
        internal AccountIdentity? Current = account;
        internal int Checks;
        public ValueTask<AccountIdentity?> GetCurrentAccountAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Checks);
            return ValueTask.FromResult(Volatile.Read(ref Current));
        }
    }

    private static int AvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    // Isolate the account check independently of the size of the dataset. This uses the stock
    // managed SegmentCore cache, not the custom memory composition used by "native composition".
    private static async Task RunApproved(string root, int n, string output, AccountIdentity account,
        TcpStoreClientOptions settings, TcpStoreHostOptions hostOptions, IEncodedEnvelopeStore storage,
        Config<IIndexed> config, Func<int> credentialCount, bool peers, bool reuse, CancellationToken ct)
    {
        using var signing = RSA.Create(2048);
        var manifest = ManagedSetupProtocol.ClientManifest(settings.Manifest);
        var connection = settings with { Manifest = manifest };
        var setups = new[] { RepositoryReadPreference.LocalFirst, RepositoryReadPreference.RemoteFirst }
            .Select(mode => new ManagedClientSetup(mode.ToString(), "segment-core", mode, manifest,
                connection.StoreAlias, "policy-1")).ToArray();
        if (peers) setups = [setups[0] with { LocalProviderId = "memory-segment" }];
        var registry = new ManagedSetupRegistry(setups.Select(s => new ManagedSetupRegistration(s, storage,
            actor => actor.GetAccountIdentity() == account)), TcpManagedSetupAuthority.Audience(connection),
            new RsaManagedSetupSigner(signing), TimeSpan.FromMinutes(10));
        await using var host = await TcpStoreHost.StartAsync(registry.Configure(hostOptions with
        {
            ListenEndPoint = new(IPAddress.Loopback, connection.Port)
        }));
        var client = new TcpRepositoryOptions<IIndexed>
        {
            Connection = connection, Contract = config, RuntimeTypes = new(typeof(Indexed)),
            StoragePolicy = config.StoragePolicy, MaximumSnapshotRecords = n + 256
        };
        var expected = Enumerable.Range(0, n).Select(i => (IIndexed)Data.Create<Indexed>(i)).ToArray();
        await using (var seed = new TcpRepository<IIndexed>(client))
        {
            foreach (var page in expected.Chunk(128))
                await seed.SaveManyAsync(page, ct);
        }

        if (peers)
        {
            await ComparePeers(root, output, expected, account, client, setups[0], signing, credentialCount, reuse, ct);
            return;
        }
        var counts = new Dictionary<string, int>();
        foreach (var setup in setups)
        foreach (var useSession in n == 128 ? new[] { true, false } : new[] { true })
        {
            var name = (useSession ? "Approved" : "OnlineValidation") + setup.Name;
            var session = new ActiveSession(account);
            var options = client with { Connection = connection with { AccountSession = useSession ? session : null } };
            var authority = new TcpManagedSetupAuthority(options.Connection, setup.Name, manifest.ContractIdentity,
                new RsaManagedSetupVerifier(signing.ExportSubjectPublicKeyInfo()),
                new FileManagedSetupReceiptStore(Path.Combine(root, name + "-approval.json")));
            await using var repository = LocalRemoteRepositoryFactory.CreateFromServer(authority,
                [ManagedRepositoryModel<IIndexed>.FromTcp(options)], [new SegmentCoreManagedProvider<IIndexed>()],
                Path.Combine(root, name), "benchmark", new ItemCopies(), retryDelay: TimeSpan.FromMilliseconds(100));
            var series = new Series(name, n);
            long start = Stopwatch.GetTimestamp();
            await repository.InitializeAsync(ct);
            using (var ready = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                ready.CancelAfter(TimeSpan.FromMinutes(3));
                while (repository.Connection.State != RepositoryConnectionState.Online)
                    await Task.Delay(10, ready.Token);
            }
            series.SetupMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Data.CheckSet(await repository.QueryManyAsync(_ => true, ct).ToArrayAsync(ct),
                expected.ToDictionary(x => x.Id, x => x.Values()));
            Data.Check(await repository.QueryFirstByStorageKeyAsync(expected[0].Id, ct), expected[0]);

            int previous = credentialCount(), checks = Volatile.Read(ref session.Checks);
            var times = new double[24];
            start = Stopwatch.GetTimestamp();
            for (int i = 0; i < times.Length; i++)
            {
                var value = expected[(i * 197 + 31) % n];
                long one = Stopwatch.GetTimestamp();
                var actual = await repository.QueryFirstByStorageKeyAsync(value.Id, ct);
                times[i] = Stopwatch.GetElapsedTime(one).TotalMicroseconds;
                Data.Check(actual, value);
            }
            series.Record("logical-key", times, times.Length, Stopwatch.GetElapsedTime(start).TotalMilliseconds, 0);
            int callbacks = credentialCount() - previous;
            counts.Add(series.Name + "/credential-callbacks", callbacks);
            int localChecks = Volatile.Read(ref session.Checks) - checks;
            counts.Add(series.Name + "/session-checks", localChecks);
            if (useSession)
            {
                if (localChecks < times.Length) throw new InvalidOperationException("Missing current account checks.");
                Volatile.Write(ref session.Current, null);
                try
                {
                    await repository.QueryFirstByStorageKeyAsync(expected[0].Id, ct);
                    throw new InvalidOperationException("A signed-out account could still read.");
                }
                catch (UnauthorizedAccessException) { counts.Add(series.Name + "/logout-denied", 1); }
            }
            else if (callbacks < times.Length) throw new InvalidOperationException("Missing online authentication.");
            series.Verified = n + times.Length;
            series.Save(output);
        }
        await using var report = new FileStream(Path.Combine(output, "account-checks.txt"), FileMode.CreateNew);
        await JsonSerializer.SerializeAsync(report, counts, cancellationToken: ct);
    }
}
