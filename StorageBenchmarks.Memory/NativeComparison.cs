// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Accounts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Benchmarks.Memory;

// Separate from the RESP experiment. Use the real TCP host, typed repository and account checks.
// One durable remote and one dedicated, durable Memory -> SegmentCore copy per preference.
internal static partial class NativeComparison
{
    private sealed class Key : IKeyProvider, IDisposable
    {
        private readonly byte[] _value = RandomNumberGenerator.GetBytes(32);
        public ReadOnlyMemory<byte> GetCurrentKey() => _value;
        public void Dispose() => CryptographicOperations.ZeroMemory(_value);
    }

    // The composition API requires a domain copy into an existing endpoint while retaining that
    // endpoint's own envelope. The fixture has only strings and value types.
    private sealed class ItemCopies : IResilientEntityMapper<IIndexed>
    {
        public string GetStorageKey(IIndexed entity) => entity.Id;
        public IIndexed CreateDetachedCopy(IIndexed source) =>
            CachePayloads.Indexed.Deserialize(CachePayloads.Indexed.Serialize((Indexed)source));
        public void CopyValues(IIndexed source, IIndexed target) =>
            (target.Id, target.Name, target.Score, target.Team, target.Note, target.Version) =
                (source.Id, source.Name, source.Score, source.Team, source.Note, source.Version);
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        // Use a temporary key container for Windows Schannel.
        return X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
    }

    internal static async Task Run(string root, int n, string output, string mode)
    {
        const string alias = "items", authority = "idb-local:memorycomparison";
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var ct = deadline.Token;
        using var certificate = CreateCertificate();
        var limits = new TransportLimits { MaximumBatchItems = 256, MaximumPageItems = 256 };
        var manifest = new CompatibilityManifest
        {
            ApiVersion = "InterfaceDB-remote-v1", StorageEngine = "SegmentCore", StorageFormat = "1.0",
            EnvelopeFormat = TcpRepositoryOptions<IIndexed>.EnvelopeFormat,
            ContractIdentity = "MemoryFixture", ContractVersion = "1.0.0", ContractSchemaHash = "six-fields-v1",
            ImplementationManifestHash = "indexed-v1", IndexDefinitionHash = "five-queries-v1"
        };
        var policy = StoragePolicy.Default with
        {
            UsePersistentSearchIndexCatalog = false,
            WatchStorageChanges = false,
            DurabilityMode = StorageDurabilityMode.Durable
        };
        var config = new Config<IIndexed>(root, policy, ContractRepositoryType.Remote);
        var serializer = new BinaryObjectSerializer<IIndexed>(runtimeTypeAllowlist: new(typeof(Indexed)));
        ValueTask<SegmentCoreEncodedEnvelopeStore> OpenStorage() =>
            SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(root, "server"), limits,
                maximumPartitionKeys: n + 256, keyIndexFactory: new BoundedPartitionKeyIndexFactory(new() { MaximumKeys = n + 256 }));
        await using var accounts = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(root, "accounts"));
        using var key = new Key();
        await using var encrypted = await EncryptedDatabaseAccountStore.OpenAsync(accounts, new AesGcmEncryptor(key), authority);
        var authOptions = new LocalAccountOptions
        {
            Authority = authority, AccountMode = DatabaseAccountMode.SingleAccount, CreationMode = AccountCreationMode.Disabled,
            AttemptsPerMinute = 1024
        };
        using var auth = new LocalAccountAuthenticationProvider(encrypted, new Pbkdf2PasswordHasher(),
            new ConfiguredAccountCreationPolicy(authOptions), authOptions);
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var account = await auth.ProvisionFirstAccountAsync("benchmark", password);
        int requests = 0;
        TcpStoreClientOptions Connection(int port) => new()
        {
            Host = "127.0.0.1", Port = port, TargetHost = "localhost",
            StoreAlias = alias, Manifest = manifest, Limits = limits,
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, UseConnectionLogin = true,
            UseDiscoveryLogin = true, UseInlineReads = true, ExpectedAccountIdentity = account,
            CredentialsProvider = new UsernamePasswordCredentialsProvider("benchmark", _ =>
            {
                Interlocked.Increment(ref requests);
                return ValueTask.FromResult(password);
            }),
            ServerCertificateValidation = (_, peer, _, errors) => peer is not null
                && (errors & ~System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors) == 0
                && peer.GetRawCertData().AsSpan().SequenceEqual(certificate.RawData)
        };
        var hostOptions = new TcpStoreHostOptions
        {
            ListenEndPoint = new(IPAddress.Loopback, 0), ServerCertificate = certificate, Limits = limits,
            Stores = [], AuthenticationProvider = auth, AllowConnectionLogin = true,
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, MaximumConnections = 32
        };
        if (mode == "index-restart")
        {
            var shared = hostOptions with
            {
                DefaultAccessPolicy = UnrestrictedDataAccessPolicy.Instance,
                AuthorizeIdentity = (identity, selected, _) => selected == alias && identity.GetAccountIdentity() == account
            };
            await IndexRestart(root, n, output, shared, OpenStorage,
                (store, checkpoints) => new TcpStoreRegistration(alias, manifest, store).WithServerSearch(config, serializer,
                    new TcpSearchOptions { MaximumRecords = n + 256, LocalIndex = checkpoints }),
                port => new TcpRepository<IIndexed>(new()
                {
                    Contract = config, RuntimeTypes = new(typeof(Indexed)), StorageIdentityFactory = new ById<IIndexed>(),
                    StoragePolicy = policy, Serializer = serializer, MaximumSnapshotRecords = n + 256,
                    BatchMutationReads = true, UseBatchCommitCursors = true, Connection = Connection(port)
                }), () => Volatile.Read(ref requests), ct);
            return;
        }
        await using var storage = await OpenStorage();
        var reuse = mode == "composition-scalar";
        if (!reuse && mode != "composition")
        {
            await RunApproved(root, n, output, account, Connection(AvailablePort()), hostOptions, storage,
                config with { ObjectCardinality = StorageObjectCardinality.Multiple }, () => Volatile.Read(ref requests), mode is "peers" or "peers-scalar",
                mode == "peers-scalar", ct);
            return;
        }
        var registration = new TcpStoreRegistration(alias, manifest, storage).WithServerSearch(config, serializer,
            new TcpSearchOptions { MaximumRecords = n + 256 });
        await using var server = await TcpStoreHost.StartAsync(hostOptions with
        {
            Stores = [registration], DefaultAccessPolicy = UnrestrictedDataAccessPolicy.Instance,
            AuthorizeIdentity = (identity, selected, _) => selected == alias && identity.GetAccountIdentity() == account
        });
        var client = new TcpRepositoryOptions<IIndexed>
        {
            Contract = config, RuntimeTypes = new(typeof(Indexed)), StorageIdentityFactory = new ById<IIndexed>(),
            StoragePolicy = policy, Serializer = serializer, MaximumSnapshotRecords = n + 256,
            BatchMutationReads = true, UseBatchCommitCursors = true,
            Connection = Connection(server.LocalEndPoint.Port)
        };
        await using var direct = new TcpRepository<IIndexed>(client);
        var api = new Series("NativeTCP", n);
        long start = Stopwatch.GetTimestamp();
        await direct.InitializeAsync(ct);
        api.SetupMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var input = Enumerable.Range(0, n).Select(i => (IIndexed)Data.Create<Indexed>(i)).ToArray();
        var expected = Enumerable.Range(0, n).Select(i => (IIndexed)Data.Create<Indexed>(i)).ToArray();
        int width = api.BatchSize;
        var pages = input.Chunk(width).ToArray();
        var samples = new double[pages.Length];
        start = Stopwatch.GetTimestamp();
        for (int i = 0; i < pages.Length; i++)
        {
            long send = Stopwatch.GetTimestamp();
            var result = await direct.SaveManyAsync(pages[i], ct);
            samples[i] = Stopwatch.GetElapsedTime(send).TotalMicroseconds;
            if (result.Count != pages[i].Length) throw new InvalidDataException("Incomplete native batch.");
        }
        api.Record("bulk-seed", samples, n, Stopwatch.GetElapsedTime(start).TotalMilliseconds, 0);
        Data.CheckSet(await direct.QueryManyAsync(_ => true, ct).ToArrayAsync(ct),
            expected.ToDictionary(x => x.Id, x => x.Values()));
        api.Verified = n;
        var loginCounts = new Dictionary<string, int>();
        int reads = n == 128 ? 3 : 24;
        async Task CheckReads(Series series, string operation, Func<int, ValueTask<IIndexed?>> read,
            Func<int, IFields> oracle)
        {
            Data.Check(await read(0), oracle(0));
            int previous = requests;
            var times = new double[reads];
            long total = Stopwatch.GetTimestamp();
            for (int i = 0; i < reads; i++)
            {
                long one = Stopwatch.GetTimestamp();
                var value = await read(i);
                times[i] = Stopwatch.GetElapsedTime(one).TotalMicroseconds;
                Data.Check(value, oracle(i));
            }
            series.Record(operation, times, reads, Stopwatch.GetElapsedTime(total).TotalMilliseconds, 0);
            loginCounts.Add(series.Name + "/" + operation, requests - previous);
            series.Verified += reads;
        }
        int Index(int i) => (i * 197 + 31) % n;
        IFields Expected(int i) => expected[Index(i)].Values();
        await CheckReads(api, "physical-id", i => direct.GetByRecordIdAsync(Expected(i).Id, ct), Expected);
        await CheckReads(api, "logical-key", i => direct.QueryFirstByStorageKeyAsync(Expected(i).Id, ct), Expected);
        foreach (var query in Query.All)
        {
            var matches = expected.Where(query.Filter.Compile()).ToDictionary(x => x.Id, x => x.Values());
            Data.CheckSet(await direct.SearchManyAsync(query.Filter, ct).ToArrayAsync(ct), matches);
            int calls = n == 128 ? 3 : 16;
            var sets = new IIndexed[calls][];
            var times = new double[calls];
            long begin = Stopwatch.GetTimestamp();
            for (int i = 0; i < calls; i++)
            {
                long one = Stopwatch.GetTimestamp();
                sets[i] = await direct.SearchManyAsync(query.Filter, ct).ToArrayAsync(ct);
                times[i] = Stopwatch.GetElapsedTime(one).TotalMicroseconds;
            }
            api.Record("search-" + query.Name, times, calls * matches.Count, Stopwatch.GetElapsedTime(begin).TotalMilliseconds, 0);
            foreach (var set in sets) Data.CheckSet(set, matches);
        }
        api.Save(output);

        foreach (var preference in new[] { RepositoryReadPreference.LocalFirst, RepositoryReadPreference.RemoteFirst })
        {
            var result = new Series(preference.ToString(), n) { ScalarSnapshots = reuse };
            await using var remote = new TcpRepository<IIndexed>(client);
            await using var cache = await Targets.Open<IIndexed>(Path.Combine(root, preference.ToString()),
                MemoryWriteMode.WriteThrough, reuse ? StorageObjectCacheMode.StrongObject : StorageObjectCacheMode.MetadataOnly,
                reuseScalarSnapshots: reuse);
            await using var composed = new ResilientRepository<IIndexed>(cache.Repository, remote, new ItemCopies(),
                new ResilientRepositoryOptions<IIndexed>
                {
                    DatasetId = alias, CacheScope = "benchmark", ReadPreference = preference,
                    EnableBackgroundSynchronization = false, IsUnavailableException = TcpRepositoryAvailability.IsUnavailable,
                    IsEndpointWideFailureException = TcpRepositoryAvailability.IsUnavailable
                });
            start = Stopwatch.GetTimestamp();
            var sync = await composed.SynchronizeAsync(ct);
            if (!sync.IsSuccessful) throw new InvalidOperationException("Initial refresh failed.", sync.Failures.FirstOrDefault()?.Exception);
            result.SetupMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Data.CheckSet(await cache.Repository.QueryManyAsync(_ => true, ct).ToArrayAsync(ct),
                expected.ToDictionary(x => x.Id, x => x.Values()));
            result.Verified = n;
            result.Recovered = null;
            var first = (await cache.Get(Expected(0).Id))!;
            var second = (await cache.Get(Expected(0).Id))!;
            result.SharedImmutableField = ReferenceEquals(first.Note, second.Note);
            result.ExtensionBytes = first.Envelope?.ExtensionMetadata?.Length;
            if (ReferenceEquals(first, second) || ReferenceEquals(first.Envelope, second.Envelope))
                throw new InvalidDataException("Exposed a shared local copy.");
            if (first.Envelope?.ExtensionMetadata is { Length: > 0 } metadata)
            {
                var pristine = metadata.ToArray();
                metadata[0] ^= 1;
                if (!pristine.AsSpan().SequenceEqual(second.Envelope!.ExtensionMetadata))
                    throw new InvalidDataException("Shared sync metadata.");
                var fresh = await cache.Get(Expected(0).Id);
                if (!pristine.AsSpan().SequenceEqual(fresh!.Envelope!.ExtensionMetadata))
                    throw new InvalidDataException("Sync metadata changed on read.");
            }
            if (reuse && result.SharedImmutableField != true)
                throw new InvalidDataException("Scalar snapshot reuse not observed.");
            first.Note = "unsaved";
            Data.Check(second, Expected(0));
            Data.Check(await cache.Get(Expected(0).Id), Expected(0));
            await CheckReads(result, "local-copy", i => cache.Get(Expected(i).Id), Expected);
            await CheckReads(result, "logical-key", i => composed.QueryFirstByStorageKeyAsync(Expected(i).Id, ct), Expected);
            // Verify that a change made through a different real TCP client is observed at the next refresh.
            var edit = await direct.GetByRecordIdAsync(input[0].Id, ct) ?? throw new InvalidDataException();
            edit.Note += " externally changed";
            expected[0].Note = edit.Note;
            await direct.SaveAsync(edit, ct);
            start = Stopwatch.GetTimestamp();
            sync = await composed.SynchronizeAsync(ct);
            if (!sync.IsSuccessful) throw new InvalidOperationException("Delta refresh failed.", sync.Failures.FirstOrDefault()?.Exception);
            double refresh = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            result.Record("external-refresh", [refresh], 1, refresh / 1000, 0);
            Data.Check(await cache.Get(edit.Id), expected[0]);
            result.Verified++;
            result.Save(output);
        }
        await using var credentialReport = new FileStream(Path.Combine(output, "credential-counts.txt"), FileMode.CreateNew);
        await JsonSerializer.SerializeAsync(credentialReport, loginCounts, cancellationToken: ct);
    }
}
