using Idb.Storage.Files.Segments;
using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Idb.Libraries.Implementation.Serialization;
using Idb.Storage.SegmentCore.ObjectLog;

namespace Idb.Storage.SegmentCore.Tests;

[TestClass]
public sealed class SegmentCoreCompatibilityTests
{
    [TestMethod]
    public async Task ContainsKeyAsync_ReportsOnlyCommittedKeys_AndHonorsStoreLifetime()
    {
        using var root = new CompatibilityTemporaryDirectory();
        var options = Options();
        var store = await SegmentCoreStore.OpenAsync(root.Path, options);
        await using (store)
        {
            await store.SaveAsync("old", new byte[] { 1 });
            Assert.IsTrue(await store.ContainsKeyAsync("old"));
            Assert.IsFalse(await store.ContainsKeyAsync("OLD"));
            foreach (var commit in new[] { false, true })
            {
                await using var transaction = await store.BeginTransactionAsync();
                await transaction.SaveAsync("new", new byte[] { 2 });
                Assert.IsTrue(await transaction.DeleteAsync("old"));
                Assert.IsFalse(await store.ContainsKeyAsync("new"));
                Assert.IsTrue(await store.ContainsKeyAsync("old"));
                if (commit) await transaction.CommitAsync();
                else await transaction.RollbackAsync();
                Assert.AreEqual(commit, await store.ContainsKeyAsync("new"));
                Assert.AreEqual(!commit, await store.ContainsKeyAsync("old"));
            }

            await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                () => store.ContainsKeyAsync("new", new CancellationToken(true)).AsTask());
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => store.ContainsKeyAsync(" ").AsTask());
        }

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => store.ContainsKeyAsync("new").AsTask());
        await using var reopened = await SegmentCoreStore.OpenAsync(root.Path, options);
        Assert.IsTrue(await reopened.ContainsKeyAsync("new"));
        Assert.IsFalse(await reopened.ContainsKeyAsync("old"));
    }

    [TestMethod]
    public async Task StorageFormatManifest_IsCreatedAndRejectsUnsupportedMajorVersion()
    {
        using var root = new CompatibilityTemporaryDirectory();
        var options = Options();
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await store.SaveAsync("format", new byte[] { 1, 2, 3 });
            _ = await store.CheckpointAsync();
        }

        var path = Path.Combine(root.Path, "storage-format.manifest");
        Assert.IsTrue(File.Exists(path));
        var bytes = File.ReadAllBytes(path);
        BinaryPrimitives.WriteInt32LittleEndian(
            bytes.AsSpan(16),
            SegmentCoreStorageFormat.EngineMajor + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(124), Crc32C.Compute(bytes.AsSpan(0, 124)));
        File.WriteAllBytes(path, bytes);

        _ = await Assert.ThrowsExactlyAsync<SegmentCoreCompatibilityException>(
            () => SegmentCoreStore.OpenAsync(root.Path, options).AsTask());
    }

    [TestMethod]
    public void StableFormatAndPublicMaintenanceContract_AreExplicitlyVersioned()
    {
        // Inspect the loaded provider. Referencing const fields directly embeds their
        // values in this test assembly and cannot detect a mismatched runtime binary.
        static object? Published(string name) => typeof(SegmentCoreStorageFormat)
            .GetField(name, BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue();

        Assert.AreEqual(1, Published(nameof(SegmentCoreStorageFormat.PublicApiMajor)));
        Assert.AreEqual(1, Published(nameof(SegmentCoreStorageFormat.PublicApiMinor)));
        Assert.AreEqual(1, Published(nameof(SegmentCoreStorageFormat.EngineMajor)));
        Assert.AreEqual(1, Published(nameof(SegmentCoreStorageFormat.EngineMinor)));
        Assert.AreEqual(1, Published(nameof(SegmentCoreStorageFormat.ObjectLogVersion)));
        Assert.AreEqual(2, Published(nameof(SegmentCoreStorageFormat.PrimaryCheckpointVersion)));
        Assert.AreEqual("fnv1a-utf16le-hash-stripes-v1", Published(nameof(SegmentCoreStorageFormat.RouterId)));
        Assert.AreEqual("InterfaceDB.BinaryEnvelope.IDB6", Published(nameof(SegmentCoreStorageFormat.EnvelopeSerializationId)));
        var serializerMagic = typeof(BinaryObjectSerializer<>).GetField(
            "CurrentMagic",
            BindingFlags.NonPublic | BindingFlags.Static)?.GetRawConstantValue();
        Assert.AreEqual(
            SegmentCoreStorageFormat.EnvelopeSerializationId,
            $"InterfaceDB.BinaryEnvelope.{serializerMagic}",
            "SegmentCore's declared envelope identity must match the serializer's actual write format.");

        var store = typeof(SegmentCoreStore);
        Assert.IsNotNull(store.GetMethod(nameof(SegmentCoreStore.BackupAsync)));
        var restoreMethods = store.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(static method => method.Name == nameof(SegmentCoreStore.RestoreBackupAsync))
            .ToArray();
        Assert.IsTrue(restoreMethods.Any(static method =>
        {
            var parameters = method.GetParameters();
            return parameters.Length == 4
                && parameters[0].ParameterType == typeof(string)
                && parameters[1].ParameterType == typeof(string)
                && parameters[2].ParameterType == typeof(SegmentCoreOptions)
                && parameters[3].ParameterType == typeof(CancellationToken);
        }), "The original restore signature must remain available.");
        Assert.IsTrue(restoreMethods.Any(static method =>
        {
            var parameters = method.GetParameters();
            return parameters.Length == 5
                && parameters[0].ParameterType == typeof(string)
                && parameters[1].ParameterType == typeof(string)
                && parameters[2].ParameterType == typeof(SegmentCoreOptions)
                && parameters[3].ParameterType == typeof(SegmentCoreRestoreOptions)
                && parameters[4].ParameterType == typeof(CancellationToken)
                && !parameters[4].HasDefaultValue;
        }), "The admission-options restore overload must remain available.");
        Assert.IsNotNull(store.GetMethod(nameof(SegmentCoreStore.BeginTransactionAsync)));

        var maintenance = typeof(ISegmentCoreRepositoryMaintenance<>);
        Assert.IsNotNull(maintenance.GetMethod("BackupAsync"));
        Assert.IsNotNull(maintenance.GetMethod("MigrateFromAsync"));
        Assert.IsNotNull(maintenance.GetMethod("VerifyIntegrityAsync"));
    }

    [TestMethod]
    public void HashRouterIdentities_RoundTripEverySupportedAlgorithmAndSeed()
    {
        foreach (var algorithm in Enum.GetValues<SegmentCoreHashAlgorithm>())
        {
            foreach (var seed in new[] { 0L, 42L, -1L, long.MinValue, long.MaxValue })
            {
                var routerId = SegmentCoreHashRouter.GetRouterId(algorithm, seed);
                Assert.IsLessThanOrEqualTo(48, Encoding.UTF8.GetByteCount(routerId), routerId);
                Assert.IsTrue(SegmentCoreHashRouter.TryParseRouterId(routerId, out var parsed), routerId);
                Assert.AreEqual(algorithm, parsed.Algorithm, routerId);
                Assert.AreEqual(seed, parsed.Seed, routerId);
            }
        }
    }

    [TestMethod]
    [DataRow(SegmentCoreHashAlgorithm.Fnv1a32, "0000000036BDBFC6")]
    [DataRow(SegmentCoreHashAlgorithm.Fnv1a64, "B8144D83AEA7AA06")]
    [DataRow(SegmentCoreHashAlgorithm.XxHash64, "A20C0E1A1131C5B2")]
    [DataRow(SegmentCoreHashAlgorithm.XxHash3, "024EAEF07A54C3D0")]
    public void HashAlgorithms_HaveStableVersionOneVectors(
        SegmentCoreHashAlgorithm algorithm,
        string expected)
    {
        var hash = SegmentCoreHashRouter.ComputeHash("InterfaceDB/key/Ω/🚀", algorithm, seed: 1729);
        Assert.AreEqual(expected, hash.ToString("X16"));
    }

    [TestMethod]
    public async Task StoreReopen_RejectsDifferentPersistedHashRouting()
    {
        using var root = new CompatibilityTemporaryDirectory();
        var options = Options() with
        {
            LogOptions = Options().LogOptions with
            {
                HashAlgorithm = SegmentCoreHashAlgorithm.XxHash3,
                HashSeed = 1729
            }
        };
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            await store.SaveAsync("key", "value"u8.ToArray());
            _ = await store.CheckpointAsync();
        }

        await using (var reopened = await SegmentCoreStore.OpenAsync(root.Path, options))
        {
            CollectionAssert.AreEqual("value"u8.ToArray(), await reopened.GetAsync("key"));
        }

        _ = await Assert.ThrowsExactlyAsync<SegmentCoreCompatibilityException>(
            () => SegmentCoreStore.OpenAsync(
                root.Path,
                options with
                {
                    LogOptions = options.LogOptions with
                    {
                        HashAlgorithm = SegmentCoreHashAlgorithm.Fnv1a32,
                        HashSeed = 0
                    }
                }).AsTask());
    }

    [TestMethod]
    public async Task BackupRestore_InfersAndPreservesNonDefaultHashRouting()
    {
        using var root = new CompatibilityTemporaryDirectory();
        var source = Path.Combine(root.Path, "source");
        var backup = Path.Combine(root.Path, "backup");
        var restored = Path.Combine(root.Path, "restored");
        var options = Options() with
        {
            LogOptions = Options().LogOptions with
            {
                HashAlgorithm = SegmentCoreHashAlgorithm.XxHash64,
                HashSeed = 1729
            }
        };
        await using (var store = await SegmentCoreStore.OpenAsync(source, options))
        {
            await store.SaveAsync("preserved", "payload"u8.ToArray());
            _ = await store.BackupAsync(backup);
        }

        _ = await SegmentCoreStore.RestoreBackupAsync(backup, restored);
        await using (var reopened = await SegmentCoreStore.OpenAsync(restored, options))
        {
            CollectionAssert.AreEqual("payload"u8.ToArray(), await reopened.GetAsync("preserved"));
        }

        _ = await Assert.ThrowsExactlyAsync<SegmentCoreCompatibilityException>(
            () => SegmentCoreStore.OpenAsync(restored, Options()).AsTask());
    }

    [TestMethod]
    public void PublicApiSurface_MatchesTheReviewedVersionOneBaseline()
    {
        var types = typeof(SegmentCoreStore).Assembly.ExportedTypes
            .OrderBy(static type => type.FullName, StringComparer.Ordinal)
            .ToArray();
        var text = string.Join('\n', types.SelectMany(DescribeType));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        // Maintenance API 1.1 review: additive mode/options, results, estimate, optional provider
        // capability and bounded restore-admission options. Existing methods/interfaces retain
        // their signatures. Engine minor 1 is an explicit IndependentOutput capability upgrade;
        // default stores remain engine 1.0. The restore overload and options record are additive.
        // Telemetry review, 2026-10-19: only the optional SegmentCoreOptions.Telemetry
        // property was added. Removing that line reproduces the preceding approved hash.
        // Existing method signatures, default behavior and on-disk formats are unchanged.
        // Cache capability review, 2026-10-20: only ICachedEnvelopeSource<TContract>
        // and EnumerateCachedObjects were added to the adapter. Removing those two
        // lines reproduces the preceding approved hash; existing signatures/formats stay intact.
        // Physical lookup review: the optional IPhysicalEnvelopeLookup and ExistsPhysicalAsync
        // are additive; removing those two lines restores the cache-capability hash above.
        // Read handle review, 2026-12-12. Removing only the additive
        // SegmentCoreReadOptions.MaximumOpenReadHandles restores 59447B80...951077E.
        // Performance review, 2026-12-12. ContainsKeyAsync is a read-only public
        // primary-index lookup for the transport. Reflection also reports the
        // provider's internal IIndexedReadWindow hint. No signature was removed.
        // Compare the remainder against the exact preceding surface as well.
        // Offline maintenance review, 2026-12-14. The single additive type is
        // LegacySegmentCoreStoreAdapter. Recheck both earlier surfaces in full.
        // Scoped encryption, 2026-12-14. Only the envelope adapter implements the new
        // explicit migration capability. Removing that one line restores the entire prior API.
        // Reporting, 2026-12-16. Only the envelope adapter adds the optional explicit
        // report stream. Recheck the old hash without this precise interface on this type.
        // Conditional saves, 2026-12-24. Only the adapter's explicit internal
        // batch-size capability is new. Pin the entire preceding surface below.
        const string conditionalBatch = "  implements Idb.Libraries.Abstractions.Services.Serialization.IConditionalBatchStorage";
        static IEnumerable<string> BeforeConditionalBatches(Type type) => DescribeType(type)
            .Where(line => type != typeof(SegmentCoreEnvelopeRepository<>) || line != conditionalBatch);
        const string reportSource = "  implements Idb.Libraries.Abstractions.Services.Repository.IReportSource<!0:TContract>";
        static IEnumerable<string> BeforeReports(Type type) => BeforeConditionalBatches(type)
            .Where(line => type != typeof(SegmentCoreEnvelopeRepository<>) || line != reportSource);
        const string keyMigration = "  implements Idb.Libraries.Abstractions.Services.Encryption.IEncryptionKeyMigration<!0:TContract>";
        static IEnumerable<string> BeforeKeyMigration(Type type) => BeforeReports(type)
            .Where(line => type != typeof(SegmentCoreEnvelopeRepository<>) || line != keyMigration);
        var beforeKeys = types.SelectMany(BeforeKeyMigration).ToArray();
        var priorSurface = types.Where(static type => type != typeof(LegacySegmentCoreStoreAdapter))
            .SelectMany(BeforeKeyMigration).ToArray();
        var previous = priorSurface.Where(static line => line is not
            ("  implements Idb.Libraries.Abstractions.Services.Serialization.IIndexedReadWindow" or
             "  method ContainsKeyAsync`0(System.String,System.Threading.CancellationToken=null):System.Threading.Tasks.ValueTask<System.Boolean>"));
        Assert.AreEqual(
            "C43CF4EF908247A48B6026EB08B3A9ACBDF9B49F036C6196BF43BF1C388D321F",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', previous)))),
            "Expected only the reviewed lookup and internal read-window hint to differ from the earlier API.");
        Assert.AreEqual(
            "4824FBD3AA28B8EFD7B30BB9AAF3550C87018BCCE1287488606B06065B15F872",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', priorSurface)))),
            "Only the offline adapter should differ from the previous API.");
        Assert.AreEqual(
            "AC67A20A41176D0A67C74A693C5C5E6802378A9F118598F2FA6B69DAE9218B49",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', beforeKeys)))),
            "Only the scoped key migration capability should differ from the previous API.");
        Assert.AreEqual(
            "04AC1367DCD6B314B992C3A0237382A2C9F644E8CB391E3CA93390207DD4BE7D",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', types.SelectMany(BeforeReports))))),
            "Only the explicit report scan capability should differ from the previous API.");
        Assert.AreEqual(
            "E805672F808BB70BF94F72262C4CD19227368F93C852A0239BE76363BEA2F34D",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', types.SelectMany(BeforeConditionalBatches))))),
            "Only the internal conditional batch capability should differ from the previous API.");
        Assert.AreEqual(
            "4CEEC4A68E43CA44DACE3719E28F5FA8F070259F1DBC82CC4D146A24623B97ED",
            hash,
            "The public API changed. Review the API diff and apply the compatibility policy before updating the approved hash.\n"
            + text);
    }

    private static IEnumerable<string> DescribeType(Type type)
    {
        var kind = type.IsInterface ? "interface"
            : type.IsEnum ? "enum"
            : type.IsValueType ? "struct"
            : type.IsClass ? "class"
            : "type";
        yield return $"type {kind} {TypeName(type)} base={TypeName(type.BaseType)}";
        foreach (var @interface in type.GetInterfaces().OrderBy(TypeName, StringComparer.Ordinal))
        {
            yield return $"  implements {TypeName(@interface)}";
        }

        const BindingFlags flags = BindingFlags.Public
            | BindingFlags.Instance
            | BindingFlags.Static
            | BindingFlags.DeclaredOnly;
        foreach (var member in type.GetMembers(flags)
                     .Where(static member => member.MemberType is MemberTypes.Constructor
                         or MemberTypes.Method
                         or MemberTypes.Property
                         or MemberTypes.Field
                         or MemberTypes.Event)
                     .Select(DescribeMember)
                     .Where(static signature => signature is not null)
                     .OrderBy(static signature => signature, StringComparer.Ordinal))
        {
            yield return "  " + member;
        }
    }

    private static string? DescribeMember(MemberInfo member) => member switch
    {
        ConstructorInfo constructor =>
            $"ctor({string.Join(',', constructor.GetParameters().Select(DescribeParameter))})",
        MethodInfo method when !method.IsSpecialName =>
            $"method {(method.IsStatic ? "static " : string.Empty)}{method.Name}`{method.GetGenericArguments().Length}"
            + $"({string.Join(',', method.GetParameters().Select(DescribeParameter))}):{TypeName(method.ReturnType)}",
        PropertyInfo property =>
            $"property {property.Name}[{string.Join(',', property.GetIndexParameters().Select(DescribeParameter))}]"
            + $":{TypeName(property.PropertyType)} get={property.GetMethod is not null} set={property.SetMethod is not null}",
        FieldInfo field =>
            $"field {(field.IsStatic ? "static " : string.Empty)}{(field.IsInitOnly ? "readonly " : string.Empty)}"
            + $"{field.Name}:{TypeName(field.FieldType)}"
            + (field.IsLiteral ? $"={field.GetRawConstantValue()}" : string.Empty),
        EventInfo @event => $"event {@event.Name}:{TypeName(@event.EventHandlerType)}",
        _ => null
    };

    private static string DescribeParameter(ParameterInfo parameter) =>
        $"{(parameter.IsOut ? "out " : parameter.ParameterType.IsByRef ? "ref " : string.Empty)}"
        + TypeName(parameter.ParameterType.IsByRef
            ? parameter.ParameterType.GetElementType()
            : parameter.ParameterType)
        + (parameter.HasDefaultValue ? $"={parameter.DefaultValue ?? "null"}" : string.Empty);

    private static string TypeName(Type? type)
    {
        if (type is null)
        {
            return "-";
        }

        if (type.IsArray)
        {
            return TypeName(type.GetElementType()) + $"[{new string(',', type.GetArrayRank() - 1)}]";
        }

        if (type.IsGenericParameter)
        {
            return $"!{type.GenericParameterPosition}:{type.Name}";
        }

        if (!type.IsGenericType)
        {
            return type.FullName ?? type.Name;
        }

        var definitionName = type.GetGenericTypeDefinition().FullName ?? type.Name;
        var tick = definitionName.IndexOf('`');
        if (tick >= 0)
        {
            definitionName = definitionName[..tick];
        }

        return definitionName + "<" + string.Join(',', type.GetGenericArguments().Select(TypeName)) + ">";
    }

    private static SegmentCoreOptions Options() => new()
    {
        TransactionProtocol = SegmentCoreTransactionProtocol.MutationWriteAheadLog,
        LogOptions = new StripedObjectLogProbeOptions
        {
            StripeCount = 2,
            DurabilityStrategy = ObjectLogDurabilityStrategy.ExplicitFlush
        }
    };

    private sealed class CompatibilityTemporaryDirectory : IDisposable
    {
        public CompatibilityTemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "interface-db-segment-compatibility-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
            }
        }
    }
}
