using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Idb.Authentication;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Encryption;
using Idb.Libraries.Implementation.Serialization;
using Idb.Serialization.Protobuf;
using Idb.Transport;
using Idb.Transport.Repositories;
using Microsoft.IdentityModel.Tokens;

/// <summary>End-to-end costs of the public typed API, including session admission and validation.</summary>
internal static partial class TypedTcpComparison
{
    private sealed class Writes : ITcpRecordWritePolicy<IProductionGateRecord>
    {
        public bool PrepareSave(DataAccessContext context, string recordId, IProductionGateRecord? current,
            IProductionGateRecord candidate)
            => context.Identity?.SecurityIdentity is not null && recordId == candidate.Id + "-0"
                && (current is null || current.Id == candidate.Id && current.Role == candidate.Role);
        public bool AllowDelete(DataAccessContext context, string recordId, IProductionGateRecord current) => false;
    }

    internal static async Task RunAsync(string[] args)
    {
        ComparisonArguments.Validate(args, typedTcp: true);
        var paired = args.Contains("--paired-record-access");
        var projected = args.Contains("--record-access");
        if (paired && projected) throw new ArgumentException("Paired measurements already include record access.");
        var path = Path.GetFullPath(ProductionGateOptions.ParseString(args, "--output") ?? "typed-tcp.json");
        object report = paired ? await RunPairAsync(args) : await RunCaseAsync(args, projected, null);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var output = new FileStream(path, FileMode.CreateNew);
        await JsonSerializer.SerializeAsync(output, report, new JsonSerializerOptions { WriteIndented = true });
    }

    private static async Task<object> RunCaseAsync(string[] args, bool projected, PairedMeasurements? pair)
    {
        var selection = ProductionGateOptions.ParseString(args, "--features");
        var features = ComparisonFeatures.Parse(selection);
        if (string.Equals(selection, "all", StringComparison.OrdinalIgnoreCase))
            features = features with { Watchers = false, StorageEvents = false, Maintenance = false };
        if (features.Watchers || features.Maintenance || features.StorageEvents)
            throw new ArgumentException("TCP supports notifications, metrics, traces and encryption. TLS, JWT and subject isolation stay enabled.");
        var n = int.Parse(ProductionGateOptions.ParseString(args, "--records") ?? "512");
        var iterations = int.Parse(ProductionGateOptions.ParseString(args, "--iterations") ?? "20");
        if (n is < 128 or > 10_000 || iterations is < 3 or > 10_000) throw new ArgumentOutOfRangeException(nameof(args));
        var root = Path.Combine(Path.GetTempPath(), "InterfaceDbTypedTcp", Guid.NewGuid().ToString("N"));
        var reports = new List<RepositorySqlComparison.Metric>();
        const string alias = "benchmark-records";
        const string issuer = "https://benchmark.invalid";
        using var server = SerializerTransportComparison.CreateCertificate("localhost", server: true);
        using var signingKey = RSA.Create(2048);
        using var validator = new JwtAccessTokenValidator(new()
        {
            Authorities = [new()
            {
                Id = "benchmark", Issuer = issuer, Audiences = ["storage"],
                SigningKeys = [new RsaSecurityKey(signingKey.ExportParameters(false)) { KeyId = "benchmark" }]
            }]
        });
        var limits = new TransportLimits { MaximumBatchItems = 512, MaximumPageItems = 256 };
        var protobuf = args.Contains("--protobuf");
        var format = protobuf ? ProtobufObjectSerializer<IProductionGateRecord>.EnvelopeFormat
            : TcpRepositoryOptions<IProductionGateRecord>.EnvelopeFormat;
        var manifest = new CompatibilityManifest
        {
            ApiVersion = "InterfaceDB-remote-v1", StorageEngine = "SegmentCore", StorageFormat = "1.0",
            EnvelopeFormat = format,
            ContractIdentity = "ProductionGate", ContractVersion = "1.0.0", ContractSchemaHash = "six-fields-v1",
            ImplementationManifestHash = "gate-record-v1", IndexDefinitionHash = "gate-indexes-v1"
        };
        var contract = new ProductionGateContractOptions(root, StorageObjectCacheMode.MetadataOnly,
            StorageDurabilityMode.Durable) { RepositoryType = ContractRepositoryType.Remote };
        var expected = Enumerable.Range(0, n).Select(i => GateRecord.Create(i)).ToArray();
        var key = expected[n / 2].Id;
        var capacity = Math.Max(10_000, n + 1); // One extra slot for the host's durable revision clock.
        using var temporaryKey = features.Encryption ? new TemporaryKey() : null;
        IEncryptor encryptor = temporaryKey is null ? new EncryptionNone() : new AesGcmEncryptor(temporaryKey);
        IRevisionObjectSerializer<IProductionGateRecord>? serializer = protobuf ? GateSerializers.CreateProtobuf()
            : projected ? new BinaryObjectSerializer<IProductionGateRecord>(runtimeTypeAllowlist: new(typeof(ProductionGateRecord))) : null;
        if (serializer is not null && features.Encryption)
            serializer = new EncryptingObjectSerializer<IProductionGateRecord>(serializer, encryptor, limits.MaximumPayloadBytes);
        var registration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var change = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int hints = 0, otherSubjectRecords;
        var startTime = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(root);
        var telemetry = features.Metrics || features.Traces ? new ComparisonTelemetry(features, tcp: true) : null;
        try
        {
            await using var dispatcher = telemetry;
            await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(root, limits, maximumPartitionKeys: capacity,
                telemetry: telemetry?.Source, keyIndexFactory: new BoundedPartitionKeyIndexFactory(new() { MaximumKeys = capacity }));
            var storeRegistration = new TcpStoreRegistration(alias, manifest, store);
            var fields = new TcpRecordFields<IProductionGateRecord>("gate-v1",
                () => new ProductionGateRecord("", "", 0, "", "", 0))
                .Editable(r => r.Id).Editable(r => r.Name).Editable(r => r.Age)
                .Editable(r => r.Role).Editable(r => r.Content).Editable(r => r.Revision);
            if (projected) storeRegistration = storeRegistration.WithRecordAccess(contract, serializer!, fields, new Writes());
            await using var host = await TcpStoreHost.StartAsync(new()
            {
                ListenEndPoint = new(IPAddress.Loopback, 0), ServerCertificate = server, Limits = limits,
                Telemetry = telemetry?.Source,
                Stores = [storeRegistration], DefaultAccessPolicy = new SubjectDataAccessPolicy(),
                AuthenticationMode = TcpStoreAuthenticationMode.JwtBearer, TokenValidator = validator,
                AuthorizeIdentity = (identity, selected, _) => selected == alias && identity.Principal.HasClaim("scope", "storage")
            });
            var options = new TcpRepositoryOptions<IProductionGateRecord>
            {
                Contract = contract, RuntimeTypes = new(typeof(ProductionGateRecord)),
                StorageIdentityFactory = new ProductionGateIdentityFactory(contract),
                SerializerEnvelopeFormat = format,
                Serializer = projected ? null : serializer, Encryptor = projected ? new EncryptionNone() : encryptor,
                StoragePolicy = StoragePolicy.Default with { Telemetry = telemetry?.Source },
                Connection = new()
                {
                    Host = "127.0.0.1", Port = host.LocalEndPoint.Port, TargetHost = "localhost",
                    Telemetry = telemetry?.Source,
                    StoreAlias = alias, Manifest = manifest, Limits = limits,
                    AuthenticationMode = TcpStoreAuthenticationMode.JwtBearer,
                    TokenProvider = new FixedAccessTokenProvider(new AccessToken(IssueToken(signingKey, issuer))),
                    ServerCertificateValidation = SerializerTransportComparison.Pin(server)
                }
            };
            if (projected) options = options.WithRecordAccess(fields);
            await using var repository = new TcpRepository<IProductionGateRecord>(options);
            foreach (var chunk in expected.Chunk(500))
            {
                var saved = await repository.SaveManyAsync(chunk.Select(row =>
                    new ProductionGateRecord(row.Id, row.Name, row.Age, row.Role, row.Content, row.Revision)));
                if (saved.Count != chunk.Length) throw new InvalidDataException("Incomplete batch.");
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
            var baseline = snapshot.Records.ToDictionary(r => r.Id, r => ((ProductionGateRecord)r).ToGateRecord());
            if (!snapshot.IsSnapshot || baseline.Count != n || expected.Any(row => baseline[row.Id] != row))
                throw new InvalidDataException("Initial snapshot mismatch.");
            var range = expected.Where(r => r.Age >= 75).ToDictionary(row => row.Id);
            await Measure("query-exact", 1, async () =>
            {
                var actual = await repository.SearchFirstAsync(row => row.Id == key);
                if (actual is not ProductionGateRecord record || record.ToGateRecord() != expected[n / 2])
                    throw new InvalidDataException("Exact search mismatch.");
            });
            await Measure("query-range", range.Count, async () =>
            {
                var seen = new HashSet<string>();
                await foreach (var row in repository.SearchManyAsync(row => row.Age >= 75))
                    if (!seen.Add(row.Id) || range[row.Id] != ((ProductionGateRecord)row).ToGateRecord())
                        throw new InvalidDataException("Range search mismatch.");
                if (seen.Count != range.Count) throw new InvalidDataException("Incomplete range.");
            });
            await Measure("unchanged-delta", 0, async () =>
            {
                var delta = await repository.ReadDeltaAsync(snapshot.Cursor, []);
                if (delta.IsSnapshot || delta.Records.Count != 0 || delta.DeletedPhysicalKeys.Count != 0)
                    throw new InvalidDataException("Nonempty unchanged delta.");
            });
            var current = snapshot.Records.Single(row => row.Id == key);
            var priorRevision = current.Envelope!.RevisionTimestampUtcMicroseconds;
            var physicalKey = current.Envelope.EnvelopeCacheKey;
            await Measure("get-by-storage-key", 1, async () =>
            {
                var actual = await repository.QueryFirstByStorageKeyAsync(physicalKey);
                if (actual is not ProductionGateRecord record || record.ToGateRecord() != expected[n / 2]
                    || record.Envelope?.EnvelopeCacheKey != physicalKey
                    || record.Envelope.RevisionTimestampUtcMicroseconds != priorRevision)
                    throw new InvalidDataException("Storage key lookup mismatch.");
            });
            await Measure("save-existing", 1, async () =>
            {
                current.Revision++;
                current.Age = current.Age == 99 ? 100 : 99;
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
            var last = ((ProductionGateRecord)current).ToGateRecord();
            await Measure("one-key-delta", 1, async () =>
            {
                var delta = await repository.ReadDeltaAsync(snapshot.Cursor, []);
                if (delta.IsSnapshot || delta.DeletedPhysicalKeys.Count != 0 ||
                    ((ProductionGateRecord)delta.Records.Single()).ToGateRecord() != last)
                    throw new InvalidDataException("Changed delta mismatch.");
            });
            // Measure cold client behavior separately and after the original workload
            // so these new operations cannot warm the before/after measurements.
            foreach (var exactId in new[] { false, true })
            {
                await Measure(exactId ? "fresh-record-id" : "fresh-storage-key", 1, async () =>
                {
                    await using var fresh = new TcpRepository<IProductionGateRecord>(options);
                    var actual = exactId ? await fresh.GetByRecordIdAsync(physicalKey)
                                         : await fresh.QueryFirstByStorageKeyAsync(physicalKey);
                    if (actual is not ProductionGateRecord record || record.ToGateRecord() != last
                        || record.Envelope?.EnvelopeCacheKey != physicalKey
                        || record.Envelope.RevisionTimestampUtcMicroseconds != priorRevision)
                        throw new InvalidDataException("Fresh client read mismatch.");
                });
            }
            var final = await repository.ReadDeltaAsync(null, []);
            expected[n / 2] = last;
            if (!final.IsSnapshot || !final.Records.Select(r => ((ProductionGateRecord)r).ToGateRecord())
                    .OrderBy(r => r.Id, StringComparer.Ordinal).SequenceEqual(expected))
                throw new InvalidDataException("Final snapshot mismatch.");

            // Same signed issuer, scope, server and serializer, different subject.
            // Keep this isolation assertion outside all measurement windows.
            await using var other = new TcpRepository<IProductionGateRecord>(options with
            {
                Connection = options.Connection with
                {
                    TokenProvider = new FixedAccessTokenProvider(new AccessToken(IssueToken(signingKey, issuer, "other-subject")))
                }
            });
            var otherView = await other.ReadDeltaAsync(null, []);
            if (await other.GetByRecordIdAsync(physicalKey) is not null)
                throw new InvalidDataException("An unrelated subject received a record by ID.");
            otherSubjectRecords = otherView.Records.Count;
            if (!otherView.IsSnapshot || otherSubjectRecords != 0 || otherView.DeletedPhysicalKeys.Count != 0)
                throw new InvalidDataException("An unrelated subject received a nonempty snapshot.");
            if (subscription?.Completion.IsCompleted == true)
                throw new InvalidDataException("The remote change subscription ended unexpectedly.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
        return new
        {
            StartedUtc = startTime, CompletedUtc = DateTimeOffset.UtcNow, Records = n, Iterations = iterations,
            Serializer = protobuf ? "Protobuf" : "MessagePack", EnvelopeFormat = format, RecordAccess = projected,
            TransportBuild = typeof(TcpStoreHost).Assembly.ManifestModule.ModuleVersionId,
            ManagedRuntime = GateRuntime.Capture(),
            Transport = "Typed repository, loopback TLS, signed JWT, subject policy, SegmentCore",
            MaximumPartitionKeys = capacity, MaximumIndexKeys = capacity,
            Effective = features, OtherSubjectRecords = otherSubjectRecords, RegistrationHints = registration.Task.IsCompletedSuccessfully ? 1 : 0,
            ChangeHints = features.Notifications ? hints - 1 : 0, Telemetry = telemetry?.Verify(),
            Verification = "Full initial/final snapshot, exact records, storage key and revision, range identities and fields, advancing revisions, deltas",
            Metrics = reports, Passed = true
        };

        async Task Measure(string operation, int count, Func<Task> action)
        {
            if (pair is not null)
            {
                reports.Add(await pair.MeasureAsync(projected, operation, count, n, iterations, action));
                return;
            }
            for (var i = 0; i < 3; i++) await action();
            var samples = new double[iterations];
            var allocated = GC.GetTotalAllocatedBytes(true);
            for (var i = 0; i < iterations; i++)
            {
                var start = Stopwatch.GetTimestamp();
                await action();
                samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            var bytes = (GC.GetTotalAllocatedBytes(true) - allocated) / (double)iterations;
            var sorted = samples.Order().ToArray();
            reports.Add(new("TcpRepository", "Subject", operation, n, count, samples, bytes,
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
