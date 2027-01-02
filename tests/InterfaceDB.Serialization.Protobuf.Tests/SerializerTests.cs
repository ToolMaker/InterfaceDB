// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using InterfaceDB.Serialization.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using global::ProtoBuf.Meta;

namespace InterfaceDB.Development.Tests.Serialization.Protobuf;

[TestClass]
public sealed class SerializerTests
{
    internal static ProtobufObjectSerializer<IRecord> Create(int limit = 1024 * 1024)
    {
        var model = RuntimeTypeModel.Create();
        model.Add(typeof(Record), false).Add(1, nameof(Record.Name)).Add(2, nameof(Record.Score))
            .Add(3, nameof(Record.Secret)).Add(4, nameof(Record.Amount)).Add(5, nameof(Record.When));
        model.Add(typeof(OtherRecord), false).Add(1, nameof(OtherRecord.Name)).Add(2, nameof(OtherRecord.Score))
            .Add(3, nameof(OtherRecord.Secret));
        return new(model, new Dictionary<string, Type> { ["record-v1"] = typeof(Record), ["other-v1"] = typeof(OtherRecord) }, limit);
    }

    private static FileObjectEnvelope<IRecord> Envelope(IRecord? record = null, string key = "order-6", long revision = 123456789) => new()
    {
        EnvelopeCacheKey = key, VersionTag = "1.0.0", RevisionTimestampUtcMicroseconds = revision,
        ObjectInstance = record ?? new Record { Name = "Unicode ☀", Score = 42, Amount = 123.456789m, When = new DateTime(2026, 11, 4) },
        ExtensionMetadata = [0, 1, 255], CacheObjectInstance = true,
        EncryptedFields = new Dictionary<string, EncryptedFieldValue>
        { ["Secret"] = new() { Ciphertext = [1, 2, 3], ProfileName = "profile", PropertyTypeName = "System.String" } }
    };

    [TestMethod]
    public void SerializerProvidersReferenceOnlyTheirOwnLibraryAndTheNeutralContract()
    {
        var contract = typeof(IObjectSerializer<>).Assembly;
        var binary = typeof(BinaryObjectSerializer<>).Assembly;
        var protobuf = typeof(ProtobufObjectSerializer<>).Assembly;
        Assert.AreEqual("InterfaceDB.Core.Abstractions", contract.GetName().Name);
        Assert.AreEqual("InterfaceDB.Serialization.MessagePack", binary.GetName().Name);
        Assert.AreEqual("InterfaceDB.Serialization.Protobuf", protobuf.GetName().Name);
        foreach (var provider in new[] { binary, protobuf })
        {
            var references = provider.GetReferencedAssemblies().Select(a => a.Name!).ToArray();
            CollectionAssert.AreEquivalent(new[] { contract.GetName().Name! },
                references.Where(n => n.StartsWith("Idb.", StringComparison.Ordinal)
                    || n.StartsWith("InterfaceDB.", StringComparison.Ordinal)).ToArray());
            Assert.AreEqual(provider == binary, references.Contains("MessagePack"));
            Assert.AreEqual(provider == protobuf, references.Contains("protobuf-net"));
        }
        Assert.IsFalse(contract.GetReferencedAssemblies().Any(a => a.Name!.Contains("MessagePack")
            || a.Name.Contains("protobuf-net")));
    }

    [TestMethod]
    public void SchemaBuilderKeepsTheExplicitFieldNumbersTypeIdsAndFrozenModel()
    {
        var builder = new ProtobufSchema<IRecord>()
            .Map<Record>("record-v1", (1, nameof(Record.Name)), (2, nameof(Record.Score)),
                (3, nameof(Record.Secret)), (4, nameof(Record.Amount)), (5, nameof(Record.When)));
        var original = builder.Build();
        var extended = builder.Map<OtherRecord>("other-v1", (1, nameof(OtherRecord.Name)),
            (2, nameof(OtherRecord.Score)), (3, nameof(OtherRecord.Secret))).Build();
        var other = Envelope(new OtherRecord { Name = "two", Score = -11, Secret = null });
        Assert.ThrowsExactly<InvalidOperationException>(() => original.Serialize(other));
        foreach (var envelope in new[] { Envelope(), other })
        {
            var bytes = Create().Serialize(envelope);
            CollectionAssert.AreEqual(bytes, extended.Serialize(envelope));
            var decoded = extended.Deserialize(bytes);
            Assert.AreEqual(envelope.ObjectInstance!.GetType(), decoded.ObjectInstance!.GetType());
            Assert.AreEqual(envelope.ObjectInstance.Score, decoded.ObjectInstance.Score);
        }
        Assert.IsFalse(extended.SupportsRetainedIndexValues);
    }

    [TestMethod]
    public async Task WrapperUsesTheProvidersStreamLimitWithoutKnowingItsFormat()
    {
        var bytes = Create().Serialize(Envelope());
        IBoundedRevisionObjectSerializer<IRecord> provider = Create(bytes.Length);
        Assert.AreEqual(bytes.Length, provider.MaximumPayloadBytes);
        var wrapper = new EncryptingObjectSerializer<IRecord>(provider, new EncryptionNone());
        using var stream = new MemoryStream();
        await wrapper.SerializeAsync(Envelope(), stream);
        CollectionAssert.AreEqual(bytes, stream.ToArray());
        stream.Position = 0;
        Assert.AreEqual(123456789L, await wrapper.ReadRevisionAsync(stream));
        stream.Position = 0;
        Assert.AreEqual("order-6", (await wrapper.DeserializeAsync(stream)).EnvelopeCacheKey);

        var smaller = new EncryptingObjectSerializer<IRecord>(Create(bytes.Length - 1), new EncryptionNone());
        stream.Position = 0;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await smaller.ReadRevisionAsync(stream));
        stream.Position = 0;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await smaller.DeserializeAsync(stream));
        Assert.ThrowsExactly<InvalidDataException>(() => smaller.Serialize(Envelope()));
    }

    [TestMethod]
    public void SchemaBuilderRejectsDuplicateOrInvalidMappings()
    {
        var schema = new ProtobufSchema<IRecord>();
        Assert.ThrowsExactly<ArgumentException>(() => schema.Map<Record>("id", (0, "Name")));
        Assert.ThrowsExactly<ArgumentException>(() => schema.Map<Record>("id", (19000, "Name")));
        Assert.ThrowsExactly<ArgumentException>(() => schema.Map<Record>("id", (1, "Name"), (1, "Score")));
        Assert.ThrowsExactly<ArgumentException>(() => schema.Map<Record>("id", (1, "Name"), (2, "Name")));
        schema.Map<Record>("id", (1, "Name"));
        Assert.ThrowsExactly<ArgumentException>(() => schema.Map<Record>("id-2", (1, "Name")));
        Assert.ThrowsExactly<ArgumentException>(() => schema.Map<OtherRecord>("id", (1, "Name")));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RoundTripPreservesEnvelopeAndConcreteTypes(bool other)
    {
        var serializer = Create();
        var original = Envelope(other ? new OtherRecord { Name = null, Score = int.MinValue } : null);
        using var stream = new MemoryStream();
        await serializer.SerializeAsync(original, stream);
        var bytes = stream.ToArray();
        Assert.AreEqual(original.RevisionTimestampUtcMicroseconds, serializer.ReadRevision(bytes));
        stream.Position = 0;
        Assert.AreEqual(original.RevisionTimestampUtcMicroseconds, await serializer.ReadRevisionAsync(stream));
        stream.Position = 0;
        var restored = await serializer.DeserializeAsync(stream);
        Assert.AreEqual(original.ObjectInstance!.GetType(), restored.ObjectInstance!.GetType());
        Assert.AreEqual(original.ObjectInstance.Name, restored.ObjectInstance.Name);
        Assert.AreEqual(original.ObjectInstance.Score, restored.ObjectInstance.Score);
        Assert.AreEqual(original.EnvelopeCacheKey, restored.EnvelopeCacheKey);
        Assert.AreEqual(original.VersionTag, restored.VersionTag);
        Assert.IsTrue(restored.CacheObjectInstance);
        CollectionAssert.AreEqual(original.ExtensionMetadata, restored.ExtensionMetadata);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, restored.EncryptedFields["Secret"].Ciphertext);
        Assert.AreEqual("profile", restored.EncryptedFields["Secret"].ProfileName);
        Assert.AreEqual("System.String", restored.EncryptedFields["Secret"].PropertyTypeName);
        if (restored.ObjectInstance is Record record)
        {
            Assert.AreEqual(123.456789m, record.Amount);
            Assert.AreEqual(new DateTime(2026, 11, 4), record.When);
        }
    }

    [TestMethod]
    [DataRow(DateTimeKind.Unspecified)]
    [DataRow(DateTimeKind.Utc)]
    [DataRow(DateTimeKind.Local)]
    public void DateTimeKindAndTicksSurviveRoundTrip(DateTimeKind kind)
    {
        var value = new DateTime(2026, 11, 4, 12, 34, 56, kind).AddTicks(1234);
        var serializer = Create();
        var restored = (Record)serializer.Deserialize(serializer.Serialize(Envelope(new Record { When = value }))).ObjectInstance!;
        Assert.AreEqual(value.Ticks, restored.When.Ticks);
        Assert.AreEqual(value.Kind, restored.When.Kind);
    }

    [TestMethod]
    public void NullAndEmptyMetadataRemainDistinct()
    {
        var serializer = Create();
        var envelope = Envelope();
        envelope.ExtensionMetadata = null;
        Assert.IsNull(serializer.Deserialize(serializer.Serialize(envelope)).ExtensionMetadata);
        envelope.ExtensionMetadata = [];
        Assert.AreEqual(0, serializer.Deserialize(serializer.Serialize(envelope)).ExtensionMetadata!.Length);
    }

    [TestMethod]
    public void UnknownTypesWrongFormatAndInvalidMetadataAreRejected()
    {
        var serializer = Create();
        var bytes = serializer.Serialize(Envelope());
        // ASCII persistent type IDs are length-preserving here.
        var text = System.Text.Encoding.UTF8.GetBytes("record-v1");
        int at = bytes.AsSpan().IndexOf(text);
        Assert.IsTrue(at >= 0);
        bytes[at] = (byte)'x';
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.Deserialize(bytes));
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.ReadRevision(bytes));
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.Deserialize([]));
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.Deserialize([0x08, 0x02]));
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.Deserialize([0x12, 0xff]));
        var envelope = Envelope(revision: -1);
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.Serialize(envelope));
        envelope = Envelope(revision: 1);
        envelope.ExtensionMetadata = new byte[EnvelopeExtensionMetadataLimits.MaximumByteLength + 1];
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.Serialize(envelope));
    }

    [TestMethod]
    public async Task BoundsAndCancellationApplyToStreamsAndArrays()
    {
        var serializer = Create(128);
        var large = Envelope(new Record { Name = new string('x', 500) });
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.Serialize(large));
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.Deserialize(new byte[129]));
        using var source = new NonSeekable(new byte[129]);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => serializer.DeserializeAsync(source).AsTask());
        using var output = new MemoryStream();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => serializer.SerializeAsync(large, output).AsTask());
        Assert.AreEqual(0L, output.Length);
        var token = new CancellationToken(true);
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => serializer.SerializeAsync(Envelope(), output, token).AsTask());
    }

    [TestMethod]
    public void EncryptionAuthenticatesTheExactRepositoryContext()
    {
        var serializer = new EncryptingObjectSerializer<IRecord>(Create(), new AesGcmEncryptor(new Keys()), 1024 * 1024);
        var bytes = serializer.Serialize(Envelope(), "store:key"u8);
        Assert.AreEqual(123456789L, serializer.ReadRevision(bytes, "store:key"u8));
        Assert.AreEqual("Unicode ☀", serializer.Deserialize(bytes, "store:key"u8).ObjectInstance!.Name);
        Assert.ThrowsExactly<CryptographicException>(() => serializer.Deserialize(bytes, "other:key"u8));
    }

    [TestMethod]
    public void EncryptionRotationPreservesContextAndProtobufData()
    {
        var keys = new RotatingKeys();
        var encryption = new AesGcmEncryptor(keys, new AesGcmEncryptorOptions
        { RotationMode = EncryptionRotationMode.ReencryptOnRead });
        var serializer = new EncryptingObjectSerializer<IRecord>(Create(), encryption, 1024 * 1024);
        var oldPayload = serializer.Serialize(Envelope(), "store:key"u8);
        keys.Active = "new";
        var rotated = serializer.DeserializeForRead(oldPayload, "store:key"u8);
        Assert.IsNotNull(rotated.ReplacementPayload);
        Assert.AreEqual(42, rotated.Envelope.ObjectInstance!.Score);
        var current = serializer.DeserializeForRead(rotated.ReplacementPayload, "store:key"u8);
        Assert.IsNull(current.ReplacementPayload);
        Assert.AreEqual(123456789L, current.Envelope.RevisionTimestampUtcMicroseconds);
        CollectionAssert.AreEqual(new byte[] { 0, 1, 255 }, current.Envelope.ExtensionMetadata);
        Assert.ThrowsExactly<CryptographicException>(() => serializer.Deserialize(rotated.ReplacementPayload, "other:key"u8));
    }

    [TestMethod]
    public void InvalidRepeatedFieldsAreRejectedBeforeCollectionGrowth()
    {
        var serializer = Create();
        var valid = serializer.Serialize(Envelope());
        var malformed = new byte[valid.Length + 512 * 1024];
        valid.CopyTo(malformed, 0);
        for (int i = valid.Length; i < malformed.Length; i += 2) malformed[i] = 0x42;
        long start = GC.GetAllocatedBytesForCurrentThread();
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.Deserialize(malformed));
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.ReadRevision(malformed));
        Assert.IsLessThan(512L * 1024, GC.GetAllocatedBytesForCurrentThread() - start);
        var bad = Envelope(key: new string('q', 65537));
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.Serialize(bad));
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.ReadRevision((byte[])[.. valid, 0x42, 3, 10, 1, 65]));
    }

    [TestMethod]
    public async Task RevisionSkipsLargeBodiesButStillValidatesTrailingFields()
    {
        var serializer = Create();
        var bytes = serializer.Serialize(Envelope(new Record { Name = new string('x', 256 * 1024) }));
        _ = serializer.ReadRevision(bytes);
        long start = GC.GetAllocatedBytesForCurrentThread();
        Assert.AreEqual(123456789L, serializer.ReadRevision(bytes));
        Assert.IsLessThan(32L * 1024, GC.GetAllocatedBytesForCurrentThread() - start);
        using var stream = new MemoryStream();
        stream.Write(bytes);
        stream.Position = 0;
        Assert.AreEqual(123456789L, await serializer.ReadRevisionAsync(stream));
        Assert.AreEqual(stream.Length, stream.Position);
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.ReadRevision(new byte[] { 0x08, 1, 0x3a, 20 }));
    }

    [TestMethod]
    public void ForgedLengthDoesNotAllocateItsAdvertisedSize()
    {
        var serializer = Create();
        _ = serializer.Deserialize(serializer.Serialize(Envelope())); // Warm up the compiled model.
        // Envelope bytes field 7 claims 16 MiB, but supplies no payload.
        byte[] truncated = [0x3a, 0x80, 0x80, 0x80, 0x08];
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.Deserialize(truncated));
        Assert.IsLessThan(1024L * 1024, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [TestMethod]
    public void IndependentWireFixtureAndUnknownFutureFieldsAreReadable()
    {
        // Protobuf wire types: field 1=version, 2=key, 3=contract version, 4=revision,
        // 5=type ID, 7=entity (field 1 string "x", field 2 int32 42).
        var bytes = Convert.FromHexString("080112016B1A013120072A097265636F72642D76313A050A0178102A");
        var serializer = Create();
        var restored = serializer.Deserialize(bytes);
        Assert.AreEqual("k", restored.EnvelopeCacheKey);
        Assert.AreEqual(7L, restored.RevisionTimestampUtcMicroseconds);
        Assert.AreEqual("x", restored.ObjectInstance!.Name);
        Assert.AreEqual(42, restored.ObjectInstance.Score);
        Assert.IsEmpty(restored.EncryptedFields);
        // The v1 writer includes decimal and date defaults and an empty metadata field.
        var canonical = Convert.FromHexString("080112016B1A013120072A097265636F72642D76313A0D0A0178102A22002A040801100F5200");
        CollectionAssert.AreEqual(canonical, serializer.Serialize(restored));
        // Unknown optional envelope field 20 must not change known data.
        Assert.AreEqual(42, serializer.Deserialize([.. bytes, 0xA0, 0x01, 0x01]).ObjectInstance!.Score);
    }

    [TestMethod]
    public void MappedContractPreservesDeclaredSubtypeTag()
    {
        var model = RuntimeTypeModel.Create();
        model.Add(typeof(Record), false).Add(1, nameof(Record.Name)).Add(2, nameof(Record.Score));
        model.Add(typeof(IRecord), false).AddSubType(10, typeof(Record));
        var serializer = new ProtobufObjectSerializer<IRecord>(model,
            new Dictionary<string, Type> { ["record-v1"] = typeof(Record) });
        var envelope = new FileObjectEnvelope<IRecord>
        {
            EnvelopeCacheKey = "k", VersionTag = "1", RevisionTimestampUtcMicroseconds = 7,
            ObjectInstance = new Record { Name = "x", Score = 42 }
        };
        // The declared contract adds the field 10 submessage (52 05) to the entity.
        var bytes = Convert.FromHexString("080112016B1A013120072A097265636F72642D76313A0752050A0178102A5200");
        CollectionAssert.AreEqual(bytes, serializer.Serialize(envelope));
        var read = serializer.Deserialize(bytes);
        Assert.IsInstanceOfType<Record>(read.ObjectInstance);
        Assert.AreEqual("x", read.ObjectInstance.Name);
        Assert.AreEqual(42, read.ObjectInstance.Score);
    }

    [TestMethod]
    public void EncryptedFieldCollectionsAreIndependentAndOrderedAcrossReads()
    {
        var serializer = Create();
        var source = Envelope();
        source.EncryptedFields["Another"] = new() { Ciphertext = [7, 8], ProfileName = "second", PropertyTypeName = "System.Int32" };
        var bytes = serializer.Serialize(source);
        var first = serializer.Deserialize(bytes);
        var second = serializer.Deserialize(bytes);
        first.EncryptedFields["Another"].Ciphertext[0] = 9;
        first.EncryptedFields.Remove("Secret");
        CollectionAssert.AreEqual(new[] { "Another", "Secret" }, second.EncryptedFields.Keys.ToArray());
        CollectionAssert.AreEqual(new byte[] { 7, 8 }, second.EncryptedFields["Another"].Ciphertext);
        CollectionAssert.AreEqual(bytes, serializer.Serialize(second));
        second.EncryptedFields.Clear();
        var plain = serializer.Serialize(second);
        var detached = serializer.Deserialize(plain);
        detached.EncryptedFields.Add("Another", source.EncryptedFields["Another"]);
        Assert.IsEmpty(serializer.Deserialize(plain).EncryptedFields);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void KeyHintNeverOverridesStoredIdentityOrDecodingRules(bool protobuf)
    {
        IObjectSerializer<IRecord> serializer = protobuf ? Create() :
            new BinaryObjectSerializer<IRecord>(runtimeTypeAllowlist: new(typeof(Record), typeof(OtherRecord)));
        var decoder = (IKeyAwareEnvelopeDecoder<IRecord>)serializer;
        var original = Envelope();
        var data = serializer.Serialize(original);
        var equivalent = new string(original.EnvelopeCacheKey.ToCharArray());
        Assert.AreSame(equivalent, decoder.Deserialize(data, equivalent).EnvelopeCacheKey);
        Assert.AreEqual("order-6", decoder.Deserialize(data, "order-5").EnvelopeCacheKey);
        Assert.AreEqual("order-6", decoder.Deserialize(data, "Order-6").EnvelopeCacheKey);

        original = Envelope(key: "clé-🍂");
        data = serializer.Serialize(original);
        Assert.AreEqual(original.EnvelopeCacheKey, decoder.Deserialize(data, "cle-🍂").EnvelopeCacheKey);
        Assert.AreEqual(original.EnvelopeCacheKey, decoder.Deserialize(data, original.EnvelopeCacheKey).EnvelopeCacheKey);
    }

    [TestMethod]
    public void RepeatedProtobufHeadersRemainStrictAndIndependentOfTheInput()
    {
        var serializer = Create();
        var original = Envelope();
        var bytes = serializer.Serialize(original);
        var first = serializer.Deserialize(bytes);
        Array.Fill(bytes, (byte)0);
        var fresh = serializer.Serialize(original);
        var second = serializer.Deserialize(fresh);
        Assert.AreSame(first.VersionTag, second.VersionTag);
        Assert.AreEqual("1.0.0", second.VersionTag);
        Assert.AreEqual(first.ImplementationTypeName, second.ImplementationTypeName);
        var different = Envelope(new OtherRecord { Score = 9 });
        different.VersionTag = "über-β";
        var another = serializer.Deserialize(serializer.Serialize(different));
        Assert.AreEqual(different.VersionTag, another.VersionTag);
        Assert.IsInstanceOfType<OtherRecord>(another.ObjectInstance);

        // Even when the first occurrence was cached, validate every repeated string.
        byte[] badUtf8 = [.. fresh, 0x1A, 0x02, 0xC3, 0x28];
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.Deserialize(badUtf8));
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.ReadRevision(badUtf8));
        byte[] unknown = [.. fresh, 0x2A, 0x01, (byte)'z'];
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.Deserialize(unknown));
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.ReadRevision(unknown));
        Assert.AreEqual("1.0.0", serializer.Deserialize(fresh).VersionTag);
    }

    [TestMethod]
    public void PlainOrderedEnvelopesMatchTheCompleteReaderIncludingFallbacks()
    {
        var normal = Create();
        var candidate = Create();
        // The fast reader requires exact, previously decoded type and contract-version bytes.
        // Prime the reference with another type and version so this fixture always takes
        // the normal path. A single application's cached hints never change thereafter.
        var other = Envelope(new OtherRecord { Name = "separate", Score = 1 });
        other.VersionTag = "other";
        _ = normal.Deserialize(normal.Serialize(other));
        var plain = Envelope();
        plain.ExtensionMetadata = null;
        plain.EncryptedFields.Clear();
        _ = candidate.Deserialize(candidate.Serialize(plain));

        foreach (long revision in new long[] { 0, 1, 127, 128, 16384, 1734210874132182, long.MaxValue })
        foreach (bool cache in new[] { true, false })
        foreach (string key in new[] { "k", "éclair-薫", new string('k', 127), new string('k', 128) })
        {
            plain = Envelope(key: key, revision: revision);
            plain.ExtensionMetadata = null;
            plain.EncryptedFields.Clear();
            plain.CacheObjectInstance = cache;
            plain.ObjectInstance!.Name = new string('x', revision % 2 == 0 ? 160 : 20);
            var payload = normal.Serialize(plain);
            Assert.AreEqual(normal.ReadRevision(payload), candidate.ReadRevision(payload));
            var direct = candidate.Deserialize(payload);
            var complete = normal.Deserialize(payload);
            Assert.AreEqual(complete.RevisionTimestampUtcMicroseconds, direct.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual(complete.VersionTag, direct.VersionTag);
            Assert.AreEqual(complete.ImplementationTypeName, direct.ImplementationTypeName);
            Assert.AreEqual(complete.EnvelopeCacheKey, direct.EnvelopeCacheKey);
            Assert.AreEqual(complete.CacheObjectInstance, direct.CacheObjectInstance);
            Assert.AreEqual(complete.ObjectInstance!.Name, direct.ObjectInstance!.Name);
            Assert.AreEqual(complete.ObjectInstance.Score, direct.ObjectInstance.Score);
            Assert.AreEqual(complete.ObjectInstance.GetType(), direct.ObjectInstance.GetType());
            Assert.AreNotSame(complete.ObjectInstance, direct.ObjectInstance);
            Assert.IsNull(direct.ExtensionMetadata);
            CollectionAssert.AreEqual(payload, candidate.Serialize(direct));
            Assert.AreEqual(key, ((IKeyAwareEnvelopeDecoder<IRecord>)candidate).Deserialize(payload, "different").EnvelopeCacheKey);
        }

        plain = Envelope(key: "key", revision: 123456789);
        plain.ExtensionMetadata = null;
        plain.EncryptedFields.Clear();
        var data = candidate.Serialize(plain);
        foreach (var cut in Enumerable.Range(0, data.Length))
        {
            byte[] prefix = data[..cut];
            Assert.AreEqual(Outcome(normal, prefix), Outcome(candidate, prefix));
        }
        // Change each header, varint, key and length byte in isolation. The
        // default entity reader is deliberately not part of a revision read.
        foreach (var value in new byte[] { 0, 1, 127, 128, 255 })
        for (int i = 0; i < data.Length; i++)
        {
            var changed = data.ToArray();
            changed[i] = value;
            Assert.AreEqual(Revision(normal, changed), Revision(candidate, changed), $"Byte {i}, value {value}");
        }
        foreach (var count in new[] { 0, 126, 127, 128, 160, 16384, 65537 })
        {
            plain.ObjectInstance!.Name = new string('x', count);
            var bytes = normal.Serialize(plain);
            Assert.AreEqual(normal.ReadRevision(bytes), candidate.ReadRevision(bytes));
        }
        var extended = normal.Serialize(Envelope());
        Assert.AreEqual(normal.ReadRevision(extended), candidate.ReadRevision(extended));
        var alternate = normal.Serialize(other);
        Assert.AreEqual(normal.ReadRevision(alternate), candidate.ReadRevision(alternate));
        byte[] lastKey = [.. data, 0x12, 0x01, 0x42];
        Assert.AreEqual("B", candidate.Deserialize(lastKey).EnvelopeCacheKey);
        byte[] replaced = [.. data, 0x20, 9];
        Assert.AreEqual(9L, candidate.ReadRevision(replaced));
        Assert.AreEqual(9L, candidate.Deserialize(replaced).RevisionTimestampUtcMicroseconds);
        byte[] corrupt = [.. data, 0x2a, 0x02, 0xc3, 0x28];
        Assert.ThrowsExactly<InvalidDataException>(() => candidate.ReadRevision(corrupt));
        Assert.ThrowsExactly<InvalidDataException>(() => candidate.Deserialize(corrupt));
        byte[] withMetadata = [.. data, 0x48, 1, 0x52, 2, 1, 2];
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, candidate.Deserialize(withMetadata).ExtensionMetadata);
        static long? Revision(ProtobufObjectSerializer<IRecord> serializer, byte[] bytes)
        {
            try { return serializer.ReadRevision(bytes); }
            catch (InvalidDataException) { return null; }
        }

        static (long?, string?, string?) Outcome(ProtobufObjectSerializer<IRecord> serializer, byte[] bytes)
        {
            var revision = Revision(serializer, bytes);
            try { var obj = serializer.Deserialize(bytes); return (revision, obj.EnvelopeCacheKey, obj.VersionTag); }
            catch (InvalidDataException) { return (revision, null, null); }
        }
    }

    [TestMethod]
    public void RevisionOnlyValidatesEveryKeyWithoutNeedingItsStringValue()
    {
        var codec = Create();
        var original = Envelope(key: "éclair-薫");
        var valid = codec.Serialize(original);
        Assert.AreEqual(original.RevisionTimestampUtcMicroseconds, codec.ReadRevision(valid));
        byte[] lastEmpty = [.. valid, 0x12, 0x00];
        byte[] malformedThenValid = [.. valid, 0x12, 0x02, 0xC3, 0x28, 0x12, 0x01, 0x41];
        byte[] tooLong = [.. valid, 0x12, 0x81, 0x80, 0x04, .. new byte[65537]];
        var noKey = Convert.FromHexString("08011A013120072A097265636F72642D76313A050A0178102A");
        foreach (var bad in new[] { lastEmpty, malformedThenValid, tooLong, noKey })
        {
            Assert.ThrowsExactly<InvalidDataException>(() => codec.ReadRevision(bad));
            Assert.ThrowsExactly<InvalidDataException>(() => codec.Deserialize(bad));
        }

        // Ordinary protobuf scalar rules still apply to duplicate, well-formed fields.
        byte[] replacement = [.. valid, 0x12, 0x01, 0x42];
        Assert.AreEqual("B", codec.Deserialize(replacement).EnvelopeCacheKey);
        Assert.AreEqual(original.RevisionTimestampUtcMicroseconds, codec.ReadRevision(replacement));
    }

    [TestMethod]
    public async Task ConcurrentFirstAccessToEmptyFieldMapsPreservesOwnership()
    {
        var file = new FileObjectEnvelope<IRecord> { ObjectInstance = new Record(), EnvelopeCacheKey = "k", VersionTag = "1" };
        var messagePack = new BinaryObjectSerializer<IRecord>(runtimeTypeAllowlist: new(typeof(Record)));
        var protobuf = Create();
        var plain = new FileObjectEnvelope<IRecord> { ObjectInstance = new Record(), EnvelopeCacheKey = "k", VersionTag = "1" };
        IObjectEnvelope<IRecord>[] envelopes = [file, messagePack.Deserialize(messagePack.Serialize(plain)), protobuf.Deserialize(protobuf.Serialize(plain))];
        foreach (var envelope in envelopes)
        {
            var maps = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => envelope.EncryptedFields)));
            Assert.IsTrue(maps.All(map => ReferenceEquals(map, envelope.EncryptedFields)));
            Assert.IsEmpty(maps[0]);
            maps[0].Add("one", new EncryptedFieldValue { Ciphertext = [7], ProfileName = "p", PropertyTypeName = "s" });
            Assert.IsTrue(envelope.EncryptedFields.ContainsKey("one"));
            Assert.IsEmpty(plain.EncryptedFields);
        }
    }

    [TestMethod]
    public void RegistrationRejectsAmbiguousOrUnmappedTypesAndFreezesTheModel()
    {
        var model = RuntimeTypeModel.Create();
        var types = new Dictionary<string, Type> { ["record"] = typeof(Record) };
        Assert.ThrowsExactly<ArgumentException>(() => new ProtobufObjectSerializer<IRecord>(model, types));
        model.Add(typeof(Record), false).Add(1, nameof(Record.Name));
        Assert.ThrowsExactly<ArgumentException>(() => new ProtobufObjectSerializer<IRecord>(model,
            new Dictionary<string, Type> { ["one"] = typeof(Record), ["two"] = typeof(Record) }));
        _ = new ProtobufObjectSerializer<IRecord>(model, types);
        Assert.ThrowsExactly<InvalidOperationException>(() => model.Add(typeof(OtherRecord), false));
    }

    [TestMethod]
    public void RevisionInspectionDoesNotMaterializeTheEntity()
    {
        var model = RuntimeTypeModel.Create();
        model.Add(typeof(CountedRecord), false).Add(1, nameof(CountedRecord.Score));
        var serializer = new ProtobufObjectSerializer<IRecord>(model,
            new Dictionary<string, Type> { ["counted"] = typeof(CountedRecord) });
        var bytes = serializer.Serialize(Envelope(new CountedRecord { Score = 3 }));
        CountedRecord.Constructions = 0;
        Assert.AreEqual(123456789L, serializer.ReadRevision(bytes));
        Assert.AreEqual(0, CountedRecord.Constructions);
        Assert.AreEqual(3, serializer.Deserialize(bytes).ObjectInstance!.Score);
        Assert.AreEqual(1, CountedRecord.Constructions);
    }

    [TestMethod]
    public void ConfiguredDepthBoundsApplyToReadsAndWrites()
    {
        static ProtobufObjectSerializer<IRecord> Serializer(int depth)
        {
            var model = RuntimeTypeModel.Create();
            model.Add(typeof(TreeRecord), false).Add(1, nameof(TreeRecord.Child));
            return new(model, new Dictionary<string, Type> { ["tree"] = typeof(TreeRecord) }, maximumDepth: depth);
        }
        TreeRecord tree = new();
        for (int i = 0; i < 20; i++) tree = new TreeRecord { Child = tree };
        var bytes = Serializer(64).Serialize(Envelope(tree));
        var bounded = Serializer(8);
        StringAssert.Contains(Assert.Throws<Exception>(() => bounded.Serialize(Envelope(tree))).Message.ToLowerInvariant(), "depth");
        StringAssert.Contains(Assert.Throws<Exception>(() => bounded.Deserialize(bytes)).ToString().ToLowerInvariant(), "depth");
    }

    [TestMethod]
    public void FrozenSerializerSupportsConcurrentCalls()
    {
        var serializer = Create();
        Parallel.For(0, 100, i =>
        {
            var envelope = Envelope(new Record { Name = i.ToString(), Score = i });
            var restored = serializer.Deserialize(serializer.Serialize(envelope));
            Assert.AreEqual(i, restored.ObjectInstance!.Score);
        });
    }

    [TestMethod]
    [DataRow("File", false, false)]
    [DataRow("File", true, false)]
    [DataRow("File", false, true)]
    [DataRow("File", true, true)]
    [DataRow("SegmentCore", false, false)]
    [DataRow("SegmentCore", true, false)]
    [DataRow("SegmentCore", false, true)]
    [DataRow("SegmentCore", true, true)]
    [DataRow("Atlas", false, false)]
    [DataRow("Atlas", true, false)]
    [DataRow("Atlas", false, true)]
    [DataRow("Atlas", true, true)]
    public async Task RepositoryReopenQueryConflictAndDelete(string engine, bool protobuf, bool weakCache)
    {
        var scratch = OperatingSystem.IsWindows() ? @"C:\Temp\InterfaceDBProtobufTests" : Path.Combine(Path.GetTempPath(), "InterfaceDBProtobufTests");
        var root = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            long revision;
            await using (var provider = Provider(root, engine, protobuf, weakCache))
            {
                var repo = provider.GetRequiredKeyedService<IRepository<IRecord>>("test");
                await repo.InitializeAsync();
                var saved = await repo.SaveAsync(new Record { Name = "saved", Score = 17, Secret = "protected" });
                revision = saved.Envelope!.RevisionTimestampUtcMicroseconds;
                var stale = await repo.QuerySingleAsync(x => x.Score == 17);
                saved.Score = 18;
                await repo.SaveAsync(saved);
                await Assert.ThrowsExactlyAsync<WriteConflictException<IRecord>>(() => repo.SaveAsync(stale).AsTask());
            }
            await using (var provider = Provider(root, engine, protobuf, weakCache))
            {
                var repo = provider.GetRequiredKeyedService<IRepository<IRecord>>("test");
                await repo.InitializeAsync();
                var saved = await repo.QuerySingleAsync(x => x.Score == 18);
                Assert.AreEqual("protected", saved.Secret);
                Assert.IsTrue(saved.Envelope!.RevisionTimestampUtcMicroseconds > revision);
                var detached = await repo.QuerySingleAsync(x => x.Score == 18);
                detached.Score = 999;
                Assert.AreEqual(18, (await repo.QuerySingleAsync(x => x.Score == 18)).Score);
                await repo.DeleteAsync(saved);
                Assert.IsNull(await repo.QueryFirstAsync(_ => true));
            }
        }
        finally
        {
            var absolute = Path.GetFullPath(root);
            if (!absolute.StartsWith(Path.GetFullPath(scratch) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Invalid owned test path.");
            if (Directory.Exists(absolute)) Directory.Delete(absolute, true);
        }
    }

    private static ServiceProvider Provider(string root, string engine, bool protobuf, bool weakCache)
    {
        var services = new ServiceCollection();
        var encryptor = new AesGcmEncryptor(new Keys());
        IRevisionObjectSerializer<IRecord> serializer = protobuf ? Create() : new BinaryObjectSerializer<IRecord>(runtimeTypeAllowlist: new(typeof(Record), typeof(OtherRecord)));
        services.AddKeyedSingleton<IObjectSerializer<IRecord>>("test", new EncryptingObjectSerializer<IRecord>(serializer, encryptor, 1024 * 1024));
        var config = new Config(root, engine, weakCache);
        if (engine == "File") services.AddKeyedSingleton<IEncryptor>("test", encryptor).AddFileRepository<IRecord>(config);
        else if (engine == "SegmentCore") services.AddSegmentCoreRepository<IRecord>(config, encryptor: encryptor);
        else InterfaceDB.Repositories.AtlasCoreServiceCollectionExtensions.AddAtlasCoreRepository<IRecord>(services, config, encryptor: encryptor);
        return services.BuildServiceProvider();
    }

    private sealed class RotatingKeys : IRotatingKeyProvider
    {
        private readonly byte[] _old = Enumerable.Repeat((byte)1, 32).ToArray();
        private readonly byte[] _new = Enumerable.Repeat((byte)2, 32).ToArray();
        public string Active { get; set; } = "old";
        public string GetActiveKeyId() => Active;
        public ReadOnlyMemory<byte> GetCurrentKey() => GetKey(Active);
        public ReadOnlyMemory<byte> GetKey(string id) => id switch
        {
            "old" => _old, "new" => _new, _ => throw new CryptographicException("Unknown test key.")
        };
    }

    private sealed class Keys : IKeyProvider
    { public ReadOnlyMemory<byte> GetCurrentKey() => Enumerable.Repeat((byte)19, 32).ToArray(); }

    private sealed class NonSeekable(byte[] bytes) : MemoryStream(bytes)
    { public override bool CanSeek => false; }

    private sealed class Config(string root, string engine, bool weakCache) : IDbContractConfigDto<IRecord>
    {
        public string EnvelopeDICacheKey => "test";
        public string ContractName => "Record";
        public string FileExtension => ".pb";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? DataRoot => root;
        public string? ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => engine == "File" ? ContractRepositoryType.FileSystem : engine == "Atlas" ? ContractRepositoryType.AtlasCore : ContractRepositoryType.SegmentCore;
        public StoragePolicy? StoragePolicy => new() { ObjectCacheMode = weakCache ? StorageObjectCacheMode.WeakObject : StorageObjectCacheMode.StrongObject };
    }
}

[StorageScope(VersionTag = "1.0.0")]
[SearchIndex]
public interface IRecord : IStoredContract<IRecord>
{
    string? Name { get; set; }
    [SearchIndex] int Score { get; set; }
    [EncryptedStorageField] string? Secret { get; set; }
}
public sealed class Record : IRecord
{
    public string? Name { get; set; }
    public int Score { get; set; }
    public string? Secret { get; set; }
    public decimal Amount { get; set; }
    public DateTime When { get; set; }
    public IObjectEnvelope<IRecord>? Envelope { get; set; }
}
public sealed class OtherRecord : IRecord
{
    public string? Name { get; set; }
    public int Score { get; set; }
    public string? Secret { get; set; }
    public IObjectEnvelope<IRecord>? Envelope { get; set; }
}

public sealed class CountedRecord : IRecord
{
    public static int Constructions;
    public CountedRecord() => Interlocked.Increment(ref Constructions);
    public string? Name { get; set; }
    public int Score { get; set; }
    public string? Secret { get; set; }
    public IObjectEnvelope<IRecord>? Envelope { get; set; }
}
public sealed class TreeRecord : IRecord
{
    public TreeRecord? Child { get; set; }
    public string? Name { get; set; }
    public int Score { get; set; }
    public string? Secret { get; set; }
    public IObjectEnvelope<IRecord>? Envelope { get; set; }
}
