// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using global::MessagePack;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class BinarySerializerScanTests
{
    [TestMethod]
    public void CanonicalEncodingOmitsBuildIdentityButRetainsRuntimeTypeMetadataAndEveryPayloadByte()
    {
        var serializer = new BinaryObjectSerializer<Record>();
        var normal = serializer.Serialize(Envelope());
        var canonical = serializer.SerializeCanonical(Envelope());
        using var stored = new MessagePackReader(normal.AsMemory(12));
        using var stable = new MessagePackReader(canonical.AsMemory(12));
        Assert.AreEqual(stored.ReadString(), stable.ReadString());
        Assert.AreEqual(stored.ReadString(), stable.ReadString());
        var storedType = stored.ReadString(); var stableType = stable.ReadString();
        StringAssert.Contains(storedType!, "Version=");
        Assert.AreEqual(typeof(Record).FullName + "," + typeof(Record).Assembly.GetName().Name, stableType);
        CollectionAssert.AreEqual(normal.AsSpan(0, 12).ToArray(), canonical.AsSpan(0, 12).ToArray());
        CollectionAssert.AreEqual(normal.AsSpan(12 + (int)stored.BytesConsumed).ToArray(), canonical.AsSpan(12 + (int)stable.BytesConsumed).ToArray());
        var changed = Envelope(); changed.ObjectInstance!.Payload[0] = 99;
        Assert.IsFalse(canonical.SequenceEqual(serializer.SerializeCanonical(changed)));
        changed = Envelope(new OtherRecord { Id = "record", Payload = [1, 2, 3] });
        Assert.IsFalse(canonical.SequenceEqual(serializer.SerializeCanonical(changed)));
    }

    private static FileObjectEnvelope<Record> Envelope(Record? record = null) => new()
    {
        EnvelopeCacheKey = "record-0", VersionTag = "1.2.3", RevisionTimestampUtcMicroseconds = 37,
        ObjectInstance = record ?? new Record { Id = "record", Payload = [1, 2, 3] },
        ExtensionMetadata = [4, 5],
        EncryptedFields = new Dictionary<string, EncryptedFieldValue> { ["field"] = new() { ProfileName = "test", Ciphertext = [9, 8] } }
    };

    [TestMethod]
    public async Task RepeatedHeaderReusesOnlyImmutableTypeNameAndOwnsMutableMetadata()
    {
        var serializer = new BinaryObjectSerializer<Record>();
        var bytes = serializer.Serialize(Envelope());
        var first = serializer.Deserialize(bytes);
        var next = serializer.Deserialize(bytes);
        Assert.AreSame(first.ImplementationTypeName, next.ImplementationTypeName, "Repeated header decoding must actually reuse the cached string.");
        Assert.AreNotSame(first, next);
        Assert.AreNotSame(first.ObjectInstance, next.ObjectInstance);
        Assert.AreNotSame(first.ObjectInstance!.Payload, next.ObjectInstance!.Payload);
        Assert.AreNotSame(first.EncryptedFields, next.EncryptedFields);
        Assert.AreNotSame(first.EncryptedFields["field"], next.EncryptedFields["field"]);
        first.ObjectInstance.Payload[0] = 99; first.ExtensionMetadata![0] = 99;
        first.EncryptedFields["field"].Ciphertext[0] = 99;
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, next.ObjectInstance.Payload);
        CollectionAssert.AreEqual(new byte[] { 4, 5 }, next.ExtensionMetadata);
        CollectionAssert.AreEqual(new byte[] { 9, 8 }, next.EncryptedFields["field"].Ciphertext);
        using var stream = new MemoryStream(bytes);
        var streamed = await serializer.DeserializeAsync(stream);
        Assert.AreEqual(next.ImplementationTypeName, streamed.ImplementationTypeName);
        Assert.AreEqual(37, streamed.RevisionTimestampUtcMicroseconds);
        CollectionAssert.AreEqual(next.ObjectInstance.Payload, streamed.ObjectInstance!.Payload);
        var headerName = next.ImplementationTypeName;
        Array.Fill(bytes, (byte)0); // A cached header must never retain the caller's mutable backing array.
        var fresh = serializer.Deserialize(serializer.Serialize(Envelope()));
        Assert.AreSame(headerName, fresh.ImplementationTypeName);
    }

    [TestMethod]
    public void EmptyHeadersRemainIndependentAndDeserializeOnlyWithTheLocalAllowlist()
    {
        var serializer = new BinaryObjectSerializer<Record>();
        var envelope = Envelope(new OtherRecord { Extra = 22 });
        envelope.EncryptedFields.Clear();
        envelope.ExtensionMetadata = null;
        var payload = serializer.Serialize(envelope);
        var first = serializer.Deserialize(payload);
        first.EncryptedFields.Add("new", new() { Ciphertext = [1], ProfileName = "profile" });
        var second = serializer.Deserialize(payload);
        Assert.AreSame(first.VersionTag, second.VersionTag);
        Assert.AreNotSame(first.EncryptedFields, second.EncryptedFields);
        Assert.IsEmpty(second.EncryptedFields);
        Assert.IsNull(second.ExtensionMetadata);
        Assert.AreEqual(22, ((OtherRecord)second.ObjectInstance!).Extra);
        var restricted = new BinaryObjectSerializer<Record>(runtimeTypeAllowlist: new(typeof(Record)));
        _ = restricted.Deserialize(restricted.Serialize(Envelope()));
        Assert.ThrowsExactly<InvalidDataException>(() => restricted.Deserialize(payload));
        Assert.AreEqual(22, ((OtherRecord)serializer.Deserialize(payload).ObjectInstance!).Extra);
    }

    [TestMethod]
    public async Task ConcurrentPolymorphicReadsKeepTypesAndEnvelopeMetadataSeparate()
    {
        var serializer = new BinaryObjectSerializer<Record>();
        var a = serializer.Serialize(Envelope());
        IObjectEnvelope<Record> other = Envelope(new OtherRecord { Id = "other", Payload = [7, 6], Extra = 123 });
        other.EnvelopeCacheKey = "other-0"; other.VersionTag = "2.0.0"; other.RevisionTimestampUtcMicroseconds = 58;
        var b = serializer.Serialize(other);
        var first = serializer.Deserialize(a);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 128; i++)
            {
                bool second = (i + worker) % 2 != 0;
                var read = serializer.Deserialize(second ? b : a);
                Assert.AreEqual(second ? typeof(OtherRecord) : typeof(Record), read.ObjectInstance!.GetType());
                Assert.AreEqual(second ? "other-0" : "record-0", read.EnvelopeCacheKey);
                Assert.AreEqual(second ? "2.0.0" : "1.2.3", read.VersionTag);
                Assert.AreEqual(second ? 58 : 37, read.RevisionTimestampUtcMicroseconds);
                CollectionAssert.AreEqual(second ? new byte[] { 7, 6 } : new byte[] { 1, 2, 3 }, read.ObjectInstance.Payload);
                if (second) Assert.AreEqual(123, ((OtherRecord)read.ObjectInstance).Extra);
                else Assert.AreSame(first.ImplementationTypeName, read.ImplementationTypeName);
            }
        })));
    }

    [TestMethod]
    [DataRow(2)] [DataRow(3)] [DataRow(4)] [DataRow(5)] [DataRow(6)]
    public void OnlyTheCurrentEnvelopeLayoutCanBeScanned(int format)
    {
        var serializer = new BinaryObjectSerializer<Record>();
        var current = serializer.Serialize(Envelope());
        using var reader = new MessagePackReader(current.AsMemory(12));
        int a = (int)reader.BytesConsumed; reader.Skip(); reader.Skip(); reader.Skip(); int namesEnd = (int)reader.BytesConsumed;
        reader.Skip(); int flagEnd = (int)reader.BytesConsumed;
        reader.Skip(); int fieldsEnd = (int)reader.BytesConsumed;
        reader.Skip(); int metadataEnd = (int)reader.BytesConsumed;
        using var stream = new MemoryStream();
        stream.Write(Encoding.ASCII.GetBytes("IDB" + format));
        if (format == 6) stream.Write(current.AsSpan(4, 8));
        stream.Write(current.AsSpan(12 + a, namesEnd - a));
        if (format >= 3) stream.Write(current.AsSpan(12 + namesEnd, flagEnd - namesEnd));
        if (format >= 4) stream.Write(current.AsSpan(12 + flagEnd, fieldsEnd - flagEnd));
        if (format >= 5) stream.Write(current.AsSpan(12 + fieldsEnd, metadataEnd - fieldsEnd));
        stream.Write(current.AsSpan(12 + metadataEnd));
        if (format != 6)
        {
            var unsupported = stream.ToArray();
            Assert.ThrowsExactly<InvalidDataException>(() => serializer.Deserialize(unsupported));
            Assert.ThrowsExactly<InvalidDataException>(() => serializer.ReadRevision(unsupported));
            return;
        }
        for (int i = 0; i < 2; i++)
        {
            var read = serializer.Deserialize(stream.ToArray());
            Assert.AreEqual("1.2.3", read.VersionTag); Assert.AreEqual("record-0", read.EnvelopeCacheKey);
            Assert.AreEqual(37, read.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual(1, read.EncryptedFields.Count);
            CollectionAssert.AreEqual(new byte[] { 4, 5 }, read.ExtensionMetadata);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, read.ObjectInstance!.Payload);
        }
    }

    [TestMethod]
    public async Task EmptyMapAndNilRemainWireCompatibleWithStreamWriter()
    {
        var codec = new BinaryObjectSerializer<Record>();
        foreach (var mode in new[] { "empty", "nil", "populated" })
        {
            var item = Envelope();
            if (mode == "empty") item.EncryptedFields.Clear();
            if (mode == "nil") item.EncryptedFields = null!;
            item.ExtensionMetadata = null;
            var encoded = codec.Serialize(item);
            using var output = new MemoryStream();
            await codec.SerializeAsync(item, output);
            CollectionAssert.AreEqual(output.ToArray(), encoded);
            var copy = codec.Deserialize(encoded);
            if (mode == "nil") Assert.IsNull(copy.EncryptedFields);
            else Assert.HasCount(mode == "empty" ? 0 : 1, copy.EncryptedFields);
            CollectionAssert.AreEqual(encoded, codec.Serialize(copy));
        }
    }

    [TestMethod]
    public void WarmHeaderStillRejectsTruncationBadTypeAndNegativeRevision()
    {
        var serializer = new BinaryObjectSerializer<Record>();
        var bytes = serializer.Serialize(Envelope());
        _ = serializer.Deserialize(bytes);
        for (int length = 0; length < bytes.Length; length++)
        {
            bool threw = false;
            try { serializer.Deserialize(bytes[..length]); } catch { threw = true; }
            Assert.IsTrue(threw, $"Truncated payload length {length} was accepted.");
        }
        var invalidRevision = (byte[])bytes.Clone(); BinaryPrimitives.WriteInt64LittleEndian(invalidRevision.AsSpan(4), -1);
        Assert.ThrowsExactly<InvalidDataException>(() => serializer.Deserialize(invalidRevision));
        using var reader = new MessagePackReader(bytes.AsMemory(12)); reader.Skip(); reader.Skip();
        int start = 12 + (int)reader.BytesConsumed; reader.Skip(); int end = 12 + (int)reader.BytesConsumed;
        foreach (var name in new string?[] { null, "", " ", "Missing.Type, Missing.Assembly", typeof(string).AssemblyQualifiedName, new string('x', 2048) })
        {
            var encoded = MessagePackSerializer.Serialize(name);
            byte[] modified = [.. bytes.AsSpan(0, start), .. encoded, .. bytes.AsSpan(end)];
            bool threw = false; try { serializer.Deserialize(modified); } catch { threw = true; }
            Assert.IsTrue(threw, $"Invalid contract type {name} was accepted.");
        }
        Assert.AreEqual(37, serializer.Deserialize(bytes).RevisionTimestampUtcMicroseconds);
    }

    [MessagePackObject(true)]
    public class Record : IStoredContract<Record>
    {
        public string Id { get; set; } = "";
        public byte[] Payload { get; set; } = [];
        [IgnoreMember] public IObjectEnvelope<Record>? Envelope { get; set; }
    }
    [MessagePackObject(true)]
    public sealed class OtherRecord : Record { public int Extra { get; set; } }
}
