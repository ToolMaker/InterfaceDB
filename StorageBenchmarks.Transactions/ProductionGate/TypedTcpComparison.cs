using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Idb.Authentication;
using Idb.Libraries.Abstractions.Enums;
using Idb.Serialization.Protobuf;
using Idb.Transport;
using Idb.Transport.Repositories;
using Microsoft.IdentityModel.Tokens;

/// <summary>End-to-end costs of the public typed API, including session admission and snapshot loading.</summary>
internal static class TypedTcpComparison
{
    internal static async Task RunAsync(string[] args)
    {
        var path = Path.GetFullPath(ProductionGateOptions.ParseString(args, "--output") ?? "typed-tcp.json");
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
        var startTime = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(root);
        try
        {
            await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(root, limits, maximumPartitionKeys: capacity,
                keyIndexFactory: new BoundedPartitionKeyIndexFactory(new() { MaximumKeys = capacity }));
            await using var host = await TcpStoreHost.StartAsync(new()
            {
                ListenEndPoint = new(IPAddress.Loopback, 0), ServerCertificate = server, Limits = limits,
                Stores = [new(alias, manifest, store)], DefaultAccessPolicy = new SubjectDataAccessPolicy(),
                AuthenticationMode = TcpStoreAuthenticationMode.JwtBearer, TokenValidator = validator,
                AuthorizeIdentity = (identity, selected, _) => selected == alias && identity.Principal.HasClaim("scope", "storage")
            });
            await using var repository = new TcpRepository<IProductionGateRecord>(new()
            {
                Contract = contract, RuntimeTypes = new(typeof(ProductionGateRecord)),
                StorageIdentityFactory = new ProductionGateIdentityFactory(contract),
                SerializerEnvelopeFormat = format,
                Serializer = protobuf ? GateSerializers.CreateProtobuf() : null,
                Connection = new()
                {
                    Host = "127.0.0.1", Port = host.LocalEndPoint.Port, TargetHost = "localhost",
                    StoreAlias = alias, Manifest = manifest, Limits = limits,
                    AuthenticationMode = TcpStoreAuthenticationMode.JwtBearer,
                    TokenProvider = new FixedAccessTokenProvider(new AccessToken(IssueToken(signingKey, issuer))),
                    ServerCertificateValidation = SerializerTransportComparison.Pin(server)
                }
            });
            foreach (var chunk in expected.Chunk(500))
            {
                var saved = await repository.SaveManyAsync(chunk.Select(row =>
                    new ProductionGateRecord(row.Id, row.Name, row.Age, row.Role, row.Content, row.Revision)));
                if (saved.Count != chunk.Length) throw new InvalidDataException("Incomplete batch.");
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
            await Measure("save-existing", 1, async () =>
            {
                current.Revision++;
                current.Age = current.Age == 99 ? 100 : 99;
                current = await repository.SaveAsync(current);
                var revision = current.Envelope!.RevisionTimestampUtcMicroseconds;
                if (revision <= priorRevision) throw new InvalidDataException("Revision did not advance.");
                priorRevision = revision;
            });
            var last = ((ProductionGateRecord)current).ToGateRecord();
            await Measure("one-key-delta", 1, async () =>
            {
                var delta = await repository.ReadDeltaAsync(snapshot.Cursor, []);
                if (delta.IsSnapshot || delta.DeletedPhysicalKeys.Count != 0 ||
                    ((ProductionGateRecord)delta.Records.Single()).ToGateRecord() != last)
                    throw new InvalidDataException("Changed delta mismatch.");
            });
            var final = await repository.ReadDeltaAsync(null, []);
            expected[n / 2] = last;
            if (!final.IsSnapshot || !final.Records.Select(r => ((ProductionGateRecord)r).ToGateRecord())
                    .OrderBy(r => r.Id, StringComparer.Ordinal).SequenceEqual(expected))
                throw new InvalidDataException("Final snapshot mismatch.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var output = new FileStream(path, FileMode.CreateNew);
        await JsonSerializer.SerializeAsync(output, new
        {
            StartedUtc = startTime, CompletedUtc = DateTimeOffset.UtcNow, Records = n, Iterations = iterations,
            Serializer = protobuf ? "Protobuf" : "MessagePack", EnvelopeFormat = format,
            ManagedRuntime = GateRuntime.Capture(),
            Transport = "Typed repository, loopback TLS, signed JWT, subject policy, SegmentCore",
            MaximumPartitionKeys = capacity, MaximumIndexKeys = capacity,
            Verification = "Full initial/final snapshot, exact records, range identities and fields, advancing revisions, deltas",
            Metrics = reports, Passed = true
        }, new JsonSerializerOptions { WriteIndented = true });

        async Task Measure(string operation, int count, Func<Task> action)
        {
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

    private static string IssueToken(RSA signingKey, string issuer)
    {
        static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var now = DateTimeOffset.UtcNow;
        var header = Encode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "at+jwt", kid = "benchmark" }));
        var body = Encode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = issuer, sub = "benchmark-subject", aud = "storage", scope = "storage",
            nbf = now.AddMinutes(-1).ToUnixTimeSeconds(), exp = now.AddHours(1).ToUnixTimeSeconds()
        }));
        var unsigned = header + "." + body;
        return unsigned + "." + Encode(signingKey.SignData(Encoding.ASCII.GetBytes(unsigned),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }
}
