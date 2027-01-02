// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using InterfaceDB.Engine.Storage.Files.Segments;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;
using InterfaceDB.Repositories.Adapters.Embedded;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Storage.SegmentCore;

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
    [DataRow(16, 2)]
    [DataRow(20, 0)]
    [DataRow(28, 1)]
    public async Task StorageFormatManifest_RequiresCurrentVersions(int offset, int unsupported)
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
            bytes.AsSpan(offset), unsupported);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(124), Crc32C.Compute(bytes.AsSpan(0, 124)));
        File.WriteAllBytes(path, bytes);

        _ = await Assert.ThrowsExactlyAsync<SegmentCoreCompatibilityException>(
            () => SegmentCoreStore.OpenAsync(root.Path, options).AsTask());
    }

    [TestMethod]
    [DataRow("storage-format.manifest")]
    [DataRow("transaction-protocol.manifest")]
    [DataRow("striped-log.manifest")]
    public async Task AStoreMissingAnIdentityMarkerIsNeverReadopted(string name)
    {
        using var root = new CompatibilityTemporaryDirectory();
        var options = Options();
        await using (var store = await SegmentCoreStore.OpenAsync(root.Path, options))
            await store.SaveAsync("key", new byte[] { 41 });
        var marker = Path.Combine(root.Path, name);
        var bytes = File.ReadAllBytes(marker);
        File.Delete(marker);
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            await using var unexpected = await SegmentCoreStore.OpenAsync(root.Path, options);
        });
        Assert.IsFalse(File.Exists(marker));
        File.WriteAllBytes(marker, bytes);
        await using var verified = await SegmentCoreStore.OpenAsync(root.Path, options);
        CollectionAssert.AreEqual(new byte[] { 41 }, await verified.GetAsync("key"));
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
        var serializer = new BinaryObjectSerializer<IProviderRecord>(
            runtimeTypeAllowlist: new(typeof(ProviderRecord)));
        var bytes = serializer.Serialize(new FileObjectEnvelope<IProviderRecord>
        {
            VersionTag = "1.0.0", EnvelopeCacheKey = "sample", ObjectInstance = new ProviderRecord { Id = "sample" }
        });
        var serializerMagic = Encoding.ASCII.GetString(bytes, 0, 4);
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
    public async Task CurrentFormat_PagedTransactionsSurviveReopenBackupAndRestore()
    {
        using var root = new CompatibilityTemporaryDirectory();
        var source = Path.Combine(root.Path, "source");
        var backup = Path.Combine(root.Path, "backup");
        var restored = Path.Combine(root.Path, "restored");
        var options = Options() with
        {
            CheckpointGenerationsToKeep = 2,
            PrimaryIndexOptions = new() { Mode = SegmentCorePrimaryIndexMode.Paged }
        };
        byte[] first = [1, 3, 5, 7, 9, 11];
        byte[] second = [2, 4, 6, 8, 10, 12];
        await using (var store = await SegmentCoreStore.OpenAsync(source, options))
        {
            await using var transaction = await store.BeginTransactionAsync();
            await transaction.SaveAsync("first", first);
            await transaction.CommitAsync();
            await store.CheckpointAsync();
            Assert.AreEqual(1L, (long)store.Count);
            Assert.IsTrue((await store.VerifyIntegrityAsync()).IsValid);
        }
        await using (var store = await SegmentCoreStore.OpenAsync(source, options))
        {
            CollectionAssert.AreEqual(first, await store.GetAsync("first"));
            await using var transaction = await store.BeginTransactionAsync();
            await transaction.SaveAsync("second", second);
            await transaction.CommitAsync();
            await store.CheckpointAsync();
            Assert.IsTrue((await store.VerifyIntegrityAsync()).IsValid);
            await store.BackupAsync(backup);
        }
        await SegmentCoreStore.RestoreBackupAsync(backup, restored, options);
        await using var reopened = await SegmentCoreStore.OpenAsync(restored, options);
        Assert.AreEqual(2L, (long)reopened.Count);
        CollectionAssert.AreEqual(first, await reopened.GetAsync("first"));
        CollectionAssert.AreEqual(second, await reopened.GetAsync("second"));
        Assert.IsTrue((await reopened.VerifyIntegrityAsync()).IsValid);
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
    public void PublicApiSurface_MatchesTheReviewedCurrentContract()
    {
        var types = typeof(SegmentCoreStore).Assembly.ExportedTypes
            .OrderBy(static type => type.FullName, StringComparer.Ordinal)
            .ToArray();
        var text = string.Join('\n', types.SelectMany(DescribeType));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        // Reviewed additions cover the file-system bridge, direct writer, write options,
        // commit diagnostics and the optional store / embedded repository barrier.
        // The legacy file-system methods remain callable. InspectVolume and
        // PhysicalReader are additive. The options record also implements the
        // internal policy used by both log adapters. No signatures were removed.
        Assert.AreEqual(
            "BCE6481C57282F957B65BD9EDDE89A33CC2D7C769AEAE51390E3633799806B8F",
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
