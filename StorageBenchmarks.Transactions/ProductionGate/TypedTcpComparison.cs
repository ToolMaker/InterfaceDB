// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Linq.Expressions;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Memory;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Accounts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using InterfaceDB.Serialization.Protobuf;
using Microsoft.IdentityModel.Tokens;

namespace InterfaceDB.Development.Benchmarks.Transactions.ProductionGate;

/// <summary>End-to-end costs of the public typed API, including session admission and validation.</summary>
public static partial class TypedTcpComparison
{
    private static bool UseJwt(string[] args)
        => ProductionGateOptions.ParseString(args, "--auth")?.ToLowerInvariant() switch
        {
            null or "password" => false,
            "jwt" => true,
            _ => throw new ArgumentException("Use --auth=password or --auth=jwt.")
        };

    private sealed class SearchIndexProbe : IPropertyIndexFactory, IIndexRepositoryFactory
    {
        private int _repositories;
        public int Repositories => Volatile.Read(ref _repositories);
        public IIndexRepository<TRow> CreateIndexRepository<TRow>() where TRow : notnull
        {
            var rows = ResidentStoreFactory.Instance.CreateIndexRepository<TRow>();
            Interlocked.Increment(ref _repositories);
            return rows;
        }

        private int _indexes;
        public int Created => Volatile.Read(ref _indexes);
        public IPropertyIndex Create(Type type, IndexFeatures features)
        {
            var index = ManagedPropertyIndexFactory.Instance.Create(type, features);
            Interlocked.Increment(ref _indexes);
            return index;
        }
    }

    private sealed class Writes : ITcpRecordWritePolicy<IProductionGateRecord>
    {
        public bool PrepareSave(DataAccessContext context, string recordId, IProductionGateRecord? current,
            IProductionGateRecord candidate)
            => context.Identity?.SecurityIdentity is not null && recordId == candidate.Id + "-0"
                && (current is null || current.Id == candidate.Id && current.Role == candidate.Role);
        public bool AllowDelete(DataAccessContext context, string recordId, IProductionGateRecord current) => false;
    }

    /// <summary>Runs the fixture against a built-in or explicitly supplied journal registration.
    /// Extra stores are local to this invocation. Built-in names cannot be replaced.</summary>
    public static async Task RunAsync(string[] args, IReadOnlyDictionary<string, StoreProfile>? additionalStores = null)
    {
        ComparisonArguments.Validate(args, typedTcp: true);
        var paired = args.Contains("--paired-record-access");
        var projected = args.Contains("--record-access");
        if (paired && (ProductionGateOptions.ParseString(args, "--batch-profile") is not null
            || ProductionGateOptions.ParseString(args, "--tcp-store") is not null))
            throw new ArgumentException("Use separate batch and paired record-access runs.");
        if (paired && (args.Contains("--verify-only") || ProductionGateOptions.ParseString(args, "--update-width") is not null))
            throw new ArgumentException("Use a separate run for verification or concurrent update negotiation.");
        if (paired && args.Contains("--server-search"))
            throw new ArgumentException("Use separate search runs for plain and projected records.");
        if (paired && projected) throw new ArgumentException("Paired measurements already include record access.");
        var path = Path.GetFullPath(ProductionGateOptions.ParseString(args, "--output") ?? "typed-tcp.json");
        object report = paired ? await RunPairAsync(args) : await RunCaseAsync(args, projected, null, additionalStores);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var output = new FileStream(path, FileMode.CreateNew);
        await JsonSerializer.SerializeAsync(output, report, new JsonSerializerOptions { WriteIndented = true });
    }

    private static async Task<object> RunCaseAsync(string[] args, bool projected, PairedMeasurements? pair,
        IReadOnlyDictionary<string, StoreProfile>? additionalStores = null)
    {
        var jwt = UseJwt(args);
        if (!int.TryParse(ProductionGateOptions.ParseString(args, "--page-size") ?? "256", out var pageSize)
            || pageSize is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(args), "Use --page-size=1 through 1024.");
        var selection = ProductionGateOptions.ParseString(args, "--features");
        var features = ComparisonFeatures.Parse(selection);
        var serverSearch = args.Contains("--server-search");
        var verifyOnly = args.Contains("--verify-only");
        var idBatches = args.Contains("--id-batches");
        var requestedWidth = ProductionGateOptions.ParseString(args, "--update-width");
        var batch = BatchProfile.Parse(ProductionGateOptions.ParseString(args, "--batch-profile"));
        var selectedStore = ProductionGateOptions.ParseString(args, "--tcp-store");
        if (batch is null && selectedStore is not null)
            throw new ArgumentException("Choose --batch-profile when selecting a TCP store.");
        if (batch is not null && (jwt || projected || features.Encryption || serverSearch || requestedWidth is not null))
            throw new ArgumentException("Batch profiles compare plain shared records with password login and client-side search.");
        var storage = StoreProfile.Select(selectedStore, additionalStores);
        var observations = batch is null ? null : new List<BatchObservation>();
        if (!int.TryParse(requestedWidth ?? "1", out var updateWidth) || updateWidth is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(args), "Use --update-width=1 through 16.");
        if (requestedWidth is not null && (jwt || projected || features.Encryption || args.Contains("--protobuf")))
            throw new ArgumentException("Use --update-width with a shared password login and plain MessagePack storage.");
        if (verifyOnly && args.Contains("--measure-index-build"))
            throw new ArgumentException("An index build measurement requires a timed run.");
        var reuse = args.Contains("--reuse-projected-index");
        var measureBuild = args.Contains("--measure-index-build");
        if (measureBuild && (jwt || !projected || !serverSearch))
            throw new ArgumentException("Use --measure-index-build with --auth=password, --server-search and --record-access.");
        if (reuse && (!projected || !serverSearch || features.Encryption))
            throw new ArgumentException("Use --reuse-projected-index with --server-search, --record-access and plain storage.");
        if (serverSearch && features.Encryption && !projected)
            throw new ArgumentException("Client-encrypted search stays local. Use --record-access for trusted host encryption.");
        var hostIndexes = new SearchIndexProbe();
        var searchBuilds = new Dictionary<string, int>(StringComparer.Ordinal);
        var firstSearchMs = new Dictionary<string, double>(StringComparer.Ordinal);
        var indexedViews = new Dictionary<string, long>(StringComparer.Ordinal);
        var decodedViews = 0L;
        long? refreshedViews = null;
        double[]? rebuildMs = null;
        int? rebuildPasswordRequests = null;
        int? beforeRefresh = null;
        int? repositoriesBeforeRefresh = null;
        if (string.Equals(selection, "all", StringComparison.OrdinalIgnoreCase))
            features = features with { Watchers = false, StorageEvents = false, Maintenance = false };
        if (features.Watchers || features.Maintenance || features.StorageEvents)
            throw new ArgumentException("TCP supports notifications, metrics, traces and encryption. TLS and authentication stay enabled.");
        var n = int.Parse(ProductionGateOptions.ParseString(args, "--records") ?? "512");
        var iterations = int.Parse(ProductionGateOptions.ParseString(args, "--iterations") ?? "20");
        if (n is < 128 or > 10_000 || iterations is < 3 or > 10_000) throw new ArgumentOutOfRangeException(nameof(args));
        var root = Path.Combine(Path.GetTempPath(), "InterfaceDbTypedTcp", Guid.NewGuid().ToString("N"));
        var reports = new List<RepositorySqlComparison.Metric>();
        const string alias = "benchmark-records";
        const string issuer = "https://benchmark.invalid";
        using var server = SerializerTransportComparison.CreateCertificate("localhost", server: true);
        using var signingKey = jwt ? RSA.Create(2048) : null;
        using var validator = jwt ? new JwtAccessTokenValidator(new()
        {
            Authorities = [new()
            {
                Id = "benchmark", Issuer = issuer, Audiences = ["storage"],
                SigningKeys = [new RsaSecurityKey(signingKey!.ExportParameters(false)) { KeyId = "benchmark" }]
            }]
        }) : null;
        var limits = new TransportLimits { MaximumBatchItems = 512, MaximumPageItems = pageSize };
        var protobuf = args.Contains("--protobuf");
        var format = protobuf ? ProtobufObjectSerializer<IProductionGateRecord>.EnvelopeFormat
            : TcpRepositoryOptions<IProductionGateRecord>.EnvelopeFormat;
        var manifest = new CompatibilityManifest
        {
            ApiVersion = "InterfaceDB-remote-v1", StorageEngine = storage.Engine, StorageFormat = "1.0",
            EnvelopeFormat = format,
            ContractIdentity = "ProductionGate", ContractVersion = "1.0.0", ContractSchemaHash = "six-fields-v1",
            ImplementationManifestHash = "gate-record-v1", IndexDefinitionHash = "gate-indexes-v1"
        };
        var contract = new ProductionGateContractOptions(root, StorageObjectCacheMode.MetadataOnly,
            StorageDurabilityMode.Durable) { RepositoryType = ContractRepositoryType.Remote };
        // Produce independent input and oracle data from the same deterministic
        // generator. Compare all six members directly on the returned contract.
        static IProductionGateRecord Input(int ordinal) => GateRecord.CreateUsing(ordinal,
            static (id, name, age, role, content, revision) => new ProductionGateRecord(id, name, age, role, content, revision));
        static bool Matches(IProductionGateRecord actual, GateRecord expected) =>
            actual.Id == expected.Id && actual.Name == expected.Name && actual.Age == expected.Age
            && actual.Role == expected.Role && actual.Content == expected.Content && actual.Revision == expected.Revision;

        var expected = Enumerable.Range(0, n).Select(i => GateRecord.Create(i)).ToArray();
        int verifiedRangeCount;
        var key = expected[n / 2].Id;
        var capacity = Math.Max(10_000, n + 1); // One extra slot for the host's durable revision clock.
        using var temporaryKey = features.Encryption ? new TemporaryKey() : null;
        IEncryptor encryptor = temporaryKey is null ? new EncryptionNone() : new AesGcmEncryptor(temporaryKey);
        // Only the six-scalar, deterministic fixture opts into retained Protobuf values.
        IRevisionObjectSerializer<IProductionGateRecord>? serializer = protobuf
            ? GateSerializers.CreateProtobuf(batch?.StableProtobuf ?? (serverSearch && (!projected || reuse)))
            : projected || serverSearch || batch is not null
                ? new BinaryObjectSerializer<IProductionGateRecord>(runtimeTypeAllowlist: new(typeof(ProductionGateRecord))) : null;
        if (serializer is not null && features.Encryption)
            serializer = new EncryptingObjectSerializer<IProductionGateRecord>(serializer, encryptor, limits.MaximumPayloadBytes);
        var registration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var change = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int hints = 0, passwordRequests = 0, coldPasswordRequests = 0, warmPasswordRequests = 0;
        int? otherSubjectRecords = null;
        double? clientInitializationMs = null;
        var startTime = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(root);
        var telemetry = features.Metrics || features.Traces ? new ComparisonTelemetry(features, tcp: true) : null;
        try
        {
            await using var dispatcher = telemetry;
            await using var store = await storage.Open(Path.Combine(root, "records"), limits, capacity, telemetry?.Source);
            const string authority = "idb-local:comparison";
            var password = jwt ? null : Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            using var accountKey = jwt ? null : new TemporaryKey();
            await using var credentials = jwt ? null :
                await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(root, "accounts"));
            await using var accounts = jwt ? null : await EncryptedDatabaseAccountStore.OpenAsync(credentials!,
                new AesGcmEncryptor(accountKey!), authority);
            var local = new LocalAccountOptions
            {
                Authority = authority, AccountMode = DatabaseAccountMode.SingleAccount, CreationMode = AccountCreationMode.Disabled
            };
            using var provider = jwt ? null : new LocalAccountAuthenticationProvider(accounts!, new Pbkdf2PasswordHasher(),
                new ConfiguredAccountCreationPolicy(local), local);
            var account = jwt ? null : await provider!.ProvisionFirstAccountAsync("benchmark", password!);
            var authentication = jwt ? TcpStoreAuthenticationMode.JwtBearer : TcpStoreAuthenticationMode.Provider;
            var storeRegistration = new TcpStoreRegistration(alias, manifest, store)
            {
                MaximumConcurrentUpdates = updateWidth
            };
            static TcpRecordFields<IProductionGateRecord> Fields(Func<IProductionGateRecord> create) =>
                new TcpRecordFields<IProductionGateRecord>("gate-v1", create)
                    .Editable(r => r.Id).Editable(r => r.Name).Editable(r => r.Age)
                    .Editable(r => r.Role).Editable(r => r.Content).Editable(r => r.Revision);
            static IProductionGateRecord Empty() => new ProductionGateRecord("", "", 0, "", "", 0);
            // Separate factories distinguish host-side index decoding from client materialization.
            if (projected) storeRegistration = storeRegistration.WithRecordAccess(contract, serializer!, Fields(() =>
            {
                Interlocked.Increment(ref decodedViews);
                return Empty();
            }), new Writes());
            if (serverSearch)
            {
                var search = new TcpSearchOptions
                {
                    IndexFactory = hostIndexes, IndexRepositoryFactory = hostIndexes, ReuseStableProjectedIndexes = reuse
                };
                storeRegistration = projected ? storeRegistration.WithServerSearch(search)
                    : storeRegistration.WithServerSearch(contract, serializer!, search);
            }
            await using var host = await TcpStoreHost.StartAsync(new()
            {
                ListenEndPoint = new(IPAddress.Loopback, 0), ServerCertificate = server, Limits = limits,
                Telemetry = telemetry?.Source,
                Stores = [storeRegistration],
                DefaultAccessPolicy = jwt ? new SubjectDataAccessPolicy() : UnrestrictedDataAccessPolicy.Instance,
                AuthenticationMode = authentication, TokenValidator = validator,
                AuthenticationProvider = provider, AllowConnectionLogin = !jwt,
                AuthorizeIdentity = (identity, selected, _) => selected == alias && (jwt
                    ? identity.Principal.HasClaim("scope", "storage") : identity.GetAccountIdentity() == account)
            });
            var options = new TcpRepositoryOptions<IProductionGateRecord>
            {
                Contract = contract, RuntimeTypes = new(typeof(ProductionGateRecord)),
                BatchMutationReads = requestedWidth is not null || batch is not null,
                UseBatchCommitCursors = requestedWidth is not null || batch is not null,
                UseBatchWritePipeline = batch?.Pipeline ?? false,
                UseConcurrentUpdates = requestedWidth is not null,
                StorageIdentityFactory = new ProductionGateIdentityFactory(contract),
                SerializerEnvelopeFormat = format,
                Serializer = projected ? null : serializer, Encryptor = projected ? new EncryptionNone() : encryptor,
                StoragePolicy = StoragePolicy.Default with { UsePersistentSearchIndexCatalog = false, Telemetry = telemetry?.Source },
                Connection = new()
                {
                    Host = "127.0.0.1", Port = host.LocalEndPoint.Port, TargetHost = "localhost",
                    Telemetry = telemetry?.Source,
                    StoreAlias = alias, Manifest = manifest, Limits = limits,
                    AuthenticationMode = authentication, UseConnectionLogin = !jwt, ExpectedAccountIdentity = account,
                    UseDiscoveryLogin = batch is not null,
                    CredentialsProvider = jwt ? null : new UsernamePasswordCredentialsProvider("benchmark", _ =>
                    {
                        Interlocked.Increment(ref passwordRequests);
                        return ValueTask.FromResult(password!);
                    }),
                    TokenProvider = jwt ? new FixedAccessTokenProvider(new AccessToken(IssueToken(signingKey!, issuer))) : null,
                    ServerCertificateValidation = SerializerTransportComparison.Pin(server)
                }
            };
            if (projected) options = options.WithRecordAccess(Fields(Empty));
            await using var repository = new TcpRepository<IProductionGateRecord>(options);
            if (!jwt)
            {
                var init = verifyOnly ? 0 : Stopwatch.GetTimestamp();
                await repository.InitializeAsync();
                if (!verifyOnly) clientInitializationMs = Stopwatch.GetElapsedTime(init).TotalMilliseconds;
                coldPasswordRequests = passwordRequests;
                if (coldPasswordRequests == 0) throw new InvalidDataException("No password login observed.");
                await repository.InitializeAsync();
                if (passwordRequests != coldPasswordRequests)
                    throw new InvalidDataException("Both peers must negotiate the password login before measuring warm calls.");
            }
            using (var observer = batch is null ? null : new BatchObserver())
            {
                foreach (var chunk in Enumerable.Range(0, n).Select(Input).Chunk(batch is null ? 500 : 200))
                {
                    observer?.Begin(verifyOnly);
                    var saved = await repository.SaveManyAsync(chunk);
                    if (observer is not null) observations!.Add(observer.Complete(chunk.Length));
                    if (saved.Count != chunk.Length) throw new InvalidDataException("Incomplete batch.");
                }
            }
            // This API sends coalesced invalidations. The first requests a snapshot.
            // Wait for that initial hint separately so it cannot count as a save notification.
            await using var subscription = features.Notifications ? repository.SubscribeChanges(() =>
            {
                if (Interlocked.Increment(ref hints) == 1) registration.TrySetResult();
                else change.TrySetResult();
                return default;
            }) : null;
            if (subscription is not null)
            {
                await subscription.Ready.WaitAsync(TimeSpan.FromSeconds(30));
                await registration.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            var snapshot = await repository.ReadDeltaAsync(null, []);
            var baseline = snapshot.Records.ToDictionary(r => r.Id, StringComparer.Ordinal);
            if (!snapshot.IsSnapshot || baseline.Count != n || expected.Any(row => !Matches(baseline[row.Id], row)))
                throw new InvalidDataException("Initial snapshot mismatch.");
            var range = expected.Where(r => r.Age >= 75).ToDictionary(row => row.Id);
            await Measure("query-exact", 1, async () =>
            {
                var actual = await repository.SearchFirstAsync(row => row.Id == key);
                if (actual is not { } record || !Matches(record, expected[n / 2]))
                    throw new InvalidDataException("Exact search mismatch.");
            });
            await Measure("query-range", range.Count, async () =>
            {
                var seen = new HashSet<string>();
                await foreach (var row in repository.SearchManyAsync(row => row.Age >= 75))
                    if (!seen.Add(row.Id) || !Matches(row, range[row.Id]))
                        throw new InvalidDataException("Range search mismatch.");
                if (seen.Count != range.Count) throw new InvalidDataException("Incomplete range.");
            });
            verifiedRangeCount = range.Count;
            if (n == 10_000 && verifiedRangeCount != 948)
                throw new InvalidDataException("The standard 10k range fixture changed. Recheck the comparison baseline.");
            if (serverSearch)
            {
                if (hostIndexes.Created == 0 || hostIndexes.Repositories == 0)
                    throw new InvalidDataException("The host did not execute an indexed search.");
                await MeasureText("query-prefix", r => r.Name.StartsWith("customer-000000", StringComparison.Ordinal),
                    r => r.Name.StartsWith("customer-000000", StringComparison.Ordinal));
                await MeasureText("query-suffix", r => r.Name.EndsWith("special-tail", StringComparison.Ordinal),
                    r => r.Name.EndsWith("special-tail", StringComparison.Ordinal));
                await MeasureText("query-contains", r => r.Content.Contains("rare-needle", StringComparison.Ordinal),
                    r => r.Content.Contains("rare-needle", StringComparison.Ordinal));
            }

            async Task MeasureText(string operation, Expression<Func<IProductionGateRecord, bool>> predicate,
                Func<GateRecord, bool> reference)
            {
                var matches = expected.Where(reference).ToDictionary(r => r.Id);
                await Measure(operation, matches.Count, async () =>
                {
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    await foreach (var row in repository.SearchManyAsync(predicate))
                        if (!seen.Add(row.Id) || !Matches(row, matches[row.Id]))
                            throw new InvalidDataException("Unexpected text match.");
                    if (seen.Count != matches.Count) throw new InvalidDataException("Incomplete text matches.");
                });
            }
            await Measure("unchanged-delta", 0, async () =>
            {
                var delta = await repository.ReadDeltaAsync(snapshot.Cursor, []);
                if (delta.IsSnapshot || delta.Records.Count != 0 || delta.DeletedPhysicalKeys.Count != 0)
                    throw new InvalidDataException("Nonempty unchanged delta.");
            });
            var current = baseline[key];
            var priorRevision = current.Envelope!.RevisionTimestampUtcMicroseconds;
            var physicalKey = current.Envelope.EnvelopeCacheKey;
            if (!jwt || idBatches)
            {
                var before = passwordRequests;
                await Measure("get-by-record-id", 1, async () =>
                {
                    var row = await repository.GetByRecordIdAsync(physicalKey);
                    if (row is not { } record || !Matches(record, expected[n / 2])
                        || record.Envelope?.EnvelopeCacheKey != physicalKey || record.Envelope.RevisionTimestampUtcMicroseconds != priorRevision)
                        throw new InvalidDataException("Record ID lookup mismatch.");
                });
                warmPasswordRequests = passwordRequests - before;
            }
            if (idBatches)
            {
                var probe = await repository.GetByRecordIdsAsync(["definitely-absent", physicalKey, physicalKey]);
                if (probe is not [null, not null, not null] || !ReferenceEquals(probe[1], probe[2])
                    || !Matches(probe[1]!, expected[n / 2]))
                    throw new InvalidDataException("Missing or duplicate ID mapped to the wrong slot.");
                foreach (var width in new[] { 8, 32, 128 })
                {
                    var records = Enumerable.Range(0, width).Select(i => expected[(width - 1 - i) * n / width]).ToArray();
                    var envelopes = records.Select(row => baseline[row.Id].Envelope!).ToArray();
                    var ids = envelopes.Select(row => row.EnvelopeCacheKey).ToArray();
                    await Measure($"get-by-record-ids-{width}", width, async () =>
                    {
                        var rows = await repository.GetByRecordIdsAsync(ids);
                        if (rows.Count != width) throw new InvalidDataException("Incomplete ID batch.");
                        for (var i = 0; i < width; i++)
                            if (rows[i] is not { } record || !Matches(record, records[i])
                                || record.Envelope?.EnvelopeCacheKey != ids[i]
                                || record.Envelope.RevisionTimestampUtcMicroseconds != envelopes[i].RevisionTimestampUtcMicroseconds)
                                throw new InvalidDataException("Wrong ID batch object or revision.");
                    });
                }
            }
            await Measure("get-by-storage-key", 1, async () =>
            {
                var actual = await repository.QueryFirstByStorageKeyAsync(physicalKey);
                if (actual is not { } record || !Matches(record, expected[n / 2])
                    || record.Envelope?.EnvelopeCacheKey != physicalKey
                    || record.Envelope.RevisionTimestampUtcMicroseconds != priorRevision)
                    throw new InvalidDataException("Storage key lookup mismatch.");
            });
            var expectedRevision = expected[n / 2].Revision;
            var expectedAge = expected[n / 2].Age;
            await Measure("save-existing", 1, async () =>
            {
                current.Revision = ++expectedRevision;
                expectedAge = expectedAge == 99 ? 100 : 99;
                current.Age = expectedAge;
                current = await repository.SaveAsync(current);
                var revision = current.Envelope!.RevisionTimestampUtcMicroseconds;
                if (revision <= priorRevision) throw new InvalidDataException("Revision did not advance.");
                priorRevision = revision;
            });
            if (subscription is not null)
            {
                await change.Task.WaitAsync(TimeSpan.FromSeconds(30));
                if (subscription.Completion.IsCompleted)
                    throw new InvalidDataException("The remote change subscription closed during saves.");
            }
            // Compute the expected result independently of the object returned by SaveAsync.
            var original = expected[n / 2];
            var last = original with { Revision = expectedRevision, Age = expectedAge };
            if (!Matches(current, last)) throw new InvalidDataException("Saved record mismatch.");
            await Measure("one-key-delta", 1, async () =>
            {
                var delta = await repository.ReadDeltaAsync(snapshot.Cursor, []);
                if (delta.IsSnapshot || delta.DeletedPhysicalKeys.Count != 0 ||
                    !Matches(delta.Records.Single(), last))
                    throw new InvalidDataException("Changed delta mismatch.");
            });
            // Measure cold client behavior separately and after the original workload
            // so these new operations cannot warm the before/after measurements.
            // Keep the original JWT cold-client workload. A password comparison reports
            // its initial setup separately and avoids hundreds of artificial cold logins.
            if (jwt) foreach (var exactId in new[] { false, true })
            {
                await Measure(exactId ? "fresh-record-id" : "fresh-storage-key", 1, async () =>
                {
                    await using var fresh = new TcpRepository<IProductionGateRecord>(options);
                    var actual = exactId ? await fresh.GetByRecordIdAsync(physicalKey)
                                         : await fresh.QueryFirstByStorageKeyAsync(physicalKey);
                    if (actual is not { } record || !Matches(record, last)
                        || record.Envelope?.EnvelopeCacheKey != physicalKey
                        || record.Envelope.RevisionTimestampUtcMicroseconds != priorRevision)
                        throw new InvalidDataException("Fresh client read mismatch.");
                });
            }
            // A fresh authenticated session verifies publication independently of
            // the client's keyed directory and index. Physical reopen is separate.
            await using var reconnected = new TcpRepository<IProductionGateRecord>(options);
            var final = await reconnected.ReadDeltaAsync(null, []);
            expected[n / 2] = last;
            if (!final.IsSnapshot || final.DeletedPhysicalKeys.Count != 0 || final.Records.Count != expected.Length
                || final.Records.Any(r => r.Envelope is null || !baseline.TryGetValue(r.Id, out var input)
                    || r.Envelope.EnvelopeCacheKey != input.Envelope!.EnvelopeCacheKey
                    || r.Envelope.RevisionTimestampUtcMicroseconds != (r.Id == key
                        ? priorRevision : input.Envelope.RevisionTimestampUtcMicroseconds))
                || !final.Records.OrderBy(r => r.Id, StringComparer.Ordinal)
                    .Zip(expected, Matches).All(static matched => matched))
                throw new InvalidDataException("Final snapshot mismatch.");

            // Exercise the change feed after the timed series. The edits all hit the same
            // key. The index must see its latest revision and ignore superseded changes.
            if (projected && serverSearch)
            {
                var initialViews = Interlocked.Read(ref decodedViews);
                beforeRefresh = hostIndexes.Created;
                repositoriesBeforeRefresh = hostIndexes.Repositories;
                if (reuse && repositoriesBeforeRefresh != 1)
                    throw new InvalidDataException("The stable query set must use one authorized memory index repository.");
                async Task VerifyCurrentAsync(TcpRepository<IProductionGateRecord> client)
                {
                    var updated = await client.SearchFirstAsync(row => row.Id == key);
                    if (updated is not { } found || !Matches(found, last)
                        || found.Envelope?.EnvelopeCacheKey != physicalKey
                        || found.Envelope.RevisionTimestampUtcMicroseconds != priorRevision)
                        throw new InvalidDataException("Search after updates returned stale data.");
                }
                await VerifyCurrentAsync(repository);
                refreshedViews = Interlocked.Read(ref decodedViews) - initialViews;
                if (measureBuild)
                {
                    // A change in negotiated limits invalidates a directory. Alternate
                    // two already logged-in clients to time a fresh index without JIT/login.
                    var otherLimits = limits with { MaximumBatchItems = limits.MaximumBatchItems - 1 };
                    await using var alternate = new TcpRepository<IProductionGateRecord>(options with
                    {
                        Connection = options.Connection with { Limits = otherLimits }
                    });
                    await alternate.InitializeAsync();
                    var logins = passwordRequests;
                    rebuildMs = new double[Math.Min(9, iterations)];
                    for (var i = 0; i < rebuildMs.Length; i++)
                    {
                        var views = Interlocked.Read(ref decodedViews);
                        var start = Stopwatch.GetTimestamp();
                        await VerifyCurrentAsync(i % 2 == 0 ? alternate : repository);
                        rebuildMs[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        if (Interlocked.Read(ref decodedViews) - views != n)
                            throw new InvalidDataException("The build probe must index every authorized row exactly once.");
                    }
                    rebuildPasswordRequests = passwordRequests - logins;
                    if (rebuildPasswordRequests != 0)
                        throw new InvalidDataException("Index build probe unexpectedly repeated the login.");
                }
            }

            // Same signed issuer, scope, server and serializer, different subject.
            // Keep this isolation assertion outside all measurement windows.
            if (jwt)
            {
                await using var other = new TcpRepository<IProductionGateRecord>(options with
                {
                    Connection = options.Connection with
                    {
                        TokenProvider = new FixedAccessTokenProvider(new AccessToken(IssueToken(signingKey!, issuer, "other-subject")))
                    }
                });
                var otherView = await other.ReadDeltaAsync(null, []);
                if (await other.GetByRecordIdAsync(physicalKey) is not null)
                    throw new InvalidDataException("An unrelated subject received a record by ID.");
                if (idBatches && await other.GetByRecordIdsAsync([physicalKey, "definitely-absent", physicalKey])
                    is not [null, null, null])
                    throw new InvalidDataException("An unrelated subject received data in a record-ID batch.");
                otherSubjectRecords = otherView.Records.Count;
                if (!otherView.IsSnapshot || otherSubjectRecords != 0 || otherView.DeletedPhysicalKeys.Count != 0)
                    throw new InvalidDataException("An unrelated subject received a nonempty snapshot.");
            }
            if (subscription?.Completion.IsCompleted == true)
                throw new InvalidDataException("The remote change subscription ended unexpectedly.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
        return new
        {
            StartedUtc = startTime, CompletedUtc = DateTimeOffset.UtcNow, Records = n, Iterations = verifyOnly ? 0 : iterations,
            VerifiedRangeCount = verifiedRangeCount,
            VerifyOnly = verifyOnly, IdBatches = idBatches, UpdateWidth = requestedWidth is null ? (int?)null : updateWidth,
            Serializer = protobuf ? "Protobuf" : "MessagePack", EnvelopeFormat = format, RecordAccess = projected,
            ServerSearch = serverSearch, ReuseStableProjectedIndexes = reuse,
            IndexStorage = serverSearch ? "Memory only" : "Client memory only",
            HostIndexRepositoriesCreated = repositoriesBeforeRefresh ?? hostIndexes.Repositories,
            HostIndexesCreated = beforeRefresh ?? hostIndexes.Created,
            IndexRebuildMs = rebuildMs, PasswordRequestsDuringRebuilds = rebuildPasswordRequests,
            HostIndexesBySearchIncludingWarmup = searchBuilds,
            HostProjectedIndexRowsIncludingWarmup = indexedViews, FirstSearchCallMs = firstSearchMs,
            HostProjectedIndexRowsAfterUpdates = refreshedViews,
            TransportBuild = typeof(TcpStoreHost).Assembly.ManifestModule.ModuleVersionId,
            ManagedRuntime = GateRuntime.Capture(),
            Transport = jwt ? $"Typed repository, loopback TLS, signed JWT, subject policy, {storage.Engine}"
                : $"Typed repository, loopback TLS, single-account password per connection, shared data, {storage.Engine}",
            StorageEngine = storage.Engine, TransactionProtocol = storage.Protocol,
            InsertBatches = batch is null ? null : new
            {
                Profile = batch.Name, RequestedPipeline = batch.Pipeline,
                RetainedValues = serializer is IStableIndexValueDecoder { SupportsRetainedIndexValues: true },
                Calls = observations
            },
            Authentication = jwt ? "jwt" : "password", DataPolicy = jwt ? "subject" : "shared",
            PageSize = pageSize, ClientInitializationMs = clientInitializationMs,
            InitialPasswordRequests = coldPasswordRequests, PasswordRequestsDuringWarmIdReads = warmPasswordRequests,
            TotalPasswordRequests = passwordRequests,
            MaximumPartitionKeys = capacity, MaximumIndexKeys = capacity,
            Effective = features, OtherSubjectRecords = otherSubjectRecords, RegistrationHints = registration.Task.IsCompletedSuccessfully ? 1 : 0,
            ChangeHints = features.Notifications ? hints - 1 : 0, Telemetry = telemetry?.Verify(),
            Verification = "Full initial/final snapshot, exact records, storage key and revision, range identities and fields, advancing revisions, deltas",
            Metrics = reports, Passed = true
        };

        async Task Measure(string operation, int count, Func<Task> action)
        {
            if (verifyOnly)
            {
                // Repeat updates to exercise both a cold directory and an existing key.
                for (var i = 0; i < (operation == "save-existing" ? 3 : 1); i++) await action();
                return;
            }
            if (pair is not null)
            {
                reports.Add(await pair.MeasureAsync(projected, operation, count, n, iterations, action));
                return;
            }
            var initialIndexes = hostIndexes.Created;
            var initialViews = Interlocked.Read(ref decodedViews);
            const int warmups = 3;
            var firstStart = Stopwatch.GetTimestamp();
            await action();
            var firstMs = Stopwatch.GetElapsedTime(firstStart).TotalMilliseconds;
            for (var i = 1; i < warmups; i++) await action();
            var samples = new double[iterations];
            var allocated = GC.GetTotalAllocatedBytes(true);
            for (var i = 0; i < iterations; i++)
            {
                var start = Stopwatch.GetTimestamp();
                await action();
                samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            var bytes = (GC.GetTotalAllocatedBytes(true) - allocated) / (double)iterations;
            // The timed search series has no writes. A stable projected view should
            // need one initial pass over the authorized records across all query shapes.
            if (serverSearch && operation.StartsWith("query-", StringComparison.Ordinal))
            {
                var created = hostIndexes.Created - initialIndexes;
                searchBuilds.Add(operation, created);
                firstSearchMs.Add(operation, firstMs);
                if (projected) indexedViews.Add(operation, Interlocked.Read(ref decodedViews) - initialViews);
                if (reuse && indexedViews[operation] != (operation == "query-exact" ? n : 0))
                    throw new InvalidDataException($"Unexpected number of view decodes during {operation}.");
                if (projected && !reuse && created < iterations + warmups)
                    throw new InvalidDataException($"Expected a projected host index for every {operation} call.");
            }
            var sorted = samples.Order().ToArray();
            reports.Add(new("TcpRepository", jwt ? "Subject" : "Shared", operation, n, count, samples, bytes,
                sorted[(iterations - 1) / 2], sorted[(int)Math.Ceiling(iterations * .95) - 1], samples.Average()));
            Console.WriteLine($"{operation} p50 {reports[^1].P50Ms:F3} ms");
        }
    }

    private static string IssueToken(RSA signingKey, string issuer, string subject = "benchmark-subject")
    {
        static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var now = DateTimeOffset.UtcNow;
        var header = Encode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "at+jwt", kid = "benchmark" }));
        var body = Encode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = issuer, sub = subject, aud = "storage", scope = "storage",
            nbf = now.AddMinutes(-1).ToUnixTimeSeconds(), exp = now.AddHours(1).ToUnixTimeSeconds()
        }));
        var unsigned = header + "." + body;
        return unsigned + "." + Encode(signingKey.SignData(Encoding.ASCII.GetBytes(unsigned),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }
}
