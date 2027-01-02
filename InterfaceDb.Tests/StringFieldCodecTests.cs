// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using System.Text;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class StringFieldCodecTests
{
    [TestMethod]
    public void FrameIsBoundedAndChecksBothHeaderAndPayload()
    {
        var codec = new StringFieldCodec(new() { MinimumBytes = 1 });
        byte[] bytes = new byte[32768];
        var frame = codec.Pack(bytes);
        Assert.AreEqual((byte)1, frame[1]);
        CollectionAssert.AreEqual(bytes, codec.Unpack(frame).ToArray());
        var smaller = new StringFieldCodec(new() { MaximumExpandedBytes = 8192 });
        Assert.ThrowsExactly<InvalidDataException>(() => smaller.Unpack(frame));
        Assert.ThrowsExactly<InvalidDataException>(() => smaller.Pack(bytes));
        var other = new StringFieldCodec(new() { Compressor = new Unavailable() });
        Assert.ThrowsExactly<NotSupportedException>(() => other.Unpack(frame));
        Assert.ThrowsExactly<InvalidDataException>(() => codec.Unpack(frame.AsMemory(0, frame.Length - 1)));
        foreach (int index in new[] { 0, 1, 4, 12, frame.Length - 1 })
        {
            var changed = frame.ToArray();
            changed[index] ^= 1;
            Assert.ThrowsExactly<InvalidDataException>(() => codec.Unpack(changed));
        }
        RandomNumberGenerator.Fill(bytes);
        var raw = codec.Pack(bytes);
        Assert.AreEqual((byte)0, raw[1]);
        CollectionAssert.AreEqual(bytes, other.Unpack(raw).ToArray());
        var gzip = new GZipStorageCompressor();
        var large = gzip.Compress(new byte[8192]);
        Assert.ThrowsExactly<InvalidDataException>(() => gzip.Decompress(large, new byte[8191]));
        Assert.ThrowsExactly<InvalidDataException>(() => gzip.Decompress(large, new byte[8193]));
    }

    [TestMethod]
    public void DecodedCiphertextIsSharedOnlyUntilAWriterRequestsThePublicBuffer()
    {
        var decoded = new byte[] { 1, 2, 3, 4 };
        var field = new EncryptedFieldValue { Ciphertext = decoded };
        StorageFieldMap.FromWire(new Dictionary<string, EncryptedFieldValue> { ["body"] = field },
            ownsDecodedBuffers: true);
        var first = StorageFieldEncryption.Copy(field);
        var second = StorageFieldEncryption.Copy(field);
        Assert.AreSame(decoded, first.CaptureCiphertext());
        Assert.AreSame(decoded, second.CaptureCiphertext());
        Assert.AreNotSame(decoded, first.Ciphertext);
        Assert.AreSame(decoded, second.CaptureCiphertext());
        var buffers = new byte[32][];
        Parallel.For(0, buffers.Length, i => buffers[i] = field.Ciphertext);
        Assert.IsTrue(buffers.All(buffer => ReferenceEquals(buffer, field.Ciphertext)));
        Assert.AreNotSame(decoded, field.Ciphertext);
        field.Ciphertext[0] = 9;
        var later = StorageFieldEncryption.Copy(field);
        field.Ciphertext[0] = 10;
        Assert.AreEqual(1, first.Ciphertext[0]);
        Assert.AreEqual(9, later.Ciphertext[0]);
    }

    [TestMethod]
    public void OwnedInsertAndUnchangedSaveShareBytesUntilWritableAccess()
    {
        var cipher = new AesGcmEncryptor(new TestKey());
        var context = StorageFieldEncryption.Context("row"u8.ToArray(), "Body");
        var field = StorageFieldEncryption.Encrypt(cipher, "story"u8.ToArray(), context, "profile", "type");
        var frame = field.CaptureCiphertext();
        var reader = StorageFieldEncryption.Copy(field);
        var save = StorageFieldEncryption.Copy(reader, context);
        Assert.AreSame(frame, reader.CaptureCiphertext());
        Assert.AreSame(frame, save.CaptureCiphertext());

        var fields = new Dictionary<string, EncryptedFieldValue> { ["Body"] = save };
        var table = StorageFieldMap.ForWire(fields);
        Assert.AreNotSame(table["Body"], save);
        Assert.AreSame(frame, table["Body"].Ciphertext);
        Assert.AreSame(frame, save.CaptureCiphertext());
        var exported = IStorageFieldTableSerializer.Export(fields);
        Assert.AreNotSame(frame, exported["Body"].Ciphertext);
        Array.Clear(exported["Body"].Ciphertext);
        Array.Clear(field.Ciphertext);
        Assert.AreEqual("story", Encoding.UTF8.GetString(cipher.Decrypt(reader.CaptureCiphertext(), context)));
    }

    [TestMethod]
    public void ProviderReusingCiphertextCannotOverwriteAnEarlierField()
    {
        var cipher = new ReusingProvider();
        var context = StorageFieldEncryption.Context("row"u8.ToArray(), "Body");
        var first = StorageFieldEncryption.Encrypt(cipher, "first"u8.ToArray(), context, "profile", "type");
        var bytes = first.CaptureCiphertext();
        var second = StorageFieldEncryption.Encrypt(cipher, "other"u8.ToArray(), context, "profile", "type");
        Assert.AreSame(bytes, first.CaptureCiphertext());
        Assert.AreEqual("first", Encoding.UTF8.GetString(bytes));
        Assert.AreEqual("other", Encoding.UTF8.GetString(second.CaptureCiphertext()));
    }

    private sealed class ReusingProvider : IContextualEncryptor, IFieldCiphertextReuse
    {
        private readonly byte[] _buffer = new byte[5];
        public byte[] Encrypt(ReadOnlySpan<byte> plain, ReadOnlySpan<byte> associatedData)
        {
            plain.CopyTo(_buffer);
            return _buffer;
        }

        public bool UsesCurrentFieldKey(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> context) => true;
        public byte[] Encrypt(ReadOnlySpan<byte> plain) => throw new NotSupportedException();
        public byte[] Decrypt(ReadOnlySpan<byte> cipher) => throw new NotSupportedException();
        public byte[] Decrypt(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> associatedData) => throw new NotSupportedException();
        public EncryptionDecryptionResult DecryptWithMetadata(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> associatedData)
            => throw new NotSupportedException();
    }

    private sealed class TestKey : IKeyProvider
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        public ReadOnlyMemory<byte> GetCurrentKey() => _key;
    }

    [TestMethod]
    public void SuppliedCiphertextAndReplacementsCannotChangeAPrivateRead()
    {
        var buffer = new byte[] { 1, 2, 3 };
        var field = new EncryptedFieldValue { Ciphertext = buffer };
        var imported = IStorageFieldTableSerializer.Import(new Dictionary<string, EncryptedFieldValue> { ["body"] = field });
        Assert.AreSame(buffer, imported["body"].Ciphertext);
        var copy = StorageFieldEncryption.Copy(field);
        buffer[0] = 9;
        Assert.AreEqual(1, copy.Ciphertext[0]);
        field = new EncryptedFieldValue { Ciphertext = [4, 5] };
        field.OwnBuffer();
        var original = StorageFieldEncryption.Copy(field);
        field.Ciphertext = buffer;
        var replacement = StorageFieldEncryption.Copy(field);
        buffer[0] = 10;
        Assert.AreEqual(4, original.Ciphertext[0]);
        Assert.AreEqual(9, replacement.Ciphertext[0]);
    }

    [TestMethod]
    public void NoKeyIsRequiredAndNoUncompressedDuplicateRemains()
    {
        var processor = new EncryptedStorageFieldProcessor<IBook>(new EncryptionNone(), null);
        var serializer = new BinaryObjectSerializer<IBook>();
        foreach (var value in new[] { null, "", " ", "éé\u0000🐇\r\n", "$idb.string/1/Body",
            string.Concat(Enumerable.Repeat("luminous forest", 3000)) })
        {
            var book = new Book { Body = value };
            var row = new FileObjectEnvelope<IBook> { EnvelopeCacheKey = "id", VersionTag = "1", ObjectInstance = book };
            processor.PrepareForStorage(book, row);
            Assert.IsNull(book.Body);
            Assert.AreEqual(0, row.EncryptedFields.Count);
            var bytes = serializer.Serialize(row);
            if (value?.Length > 1000)
            {
                Assert.IsLessThan(2000, bytes.Length);
                Assert.AreEqual(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(value)));
            }
            var restored = serializer.Deserialize(bytes);
            Assert.AreEqual(0, restored.EncryptedFields.Count);
            var read = processor.WrapForRead(restored.ObjectInstance!, restored);
            var first = read.Body;
            Assert.AreEqual(value, first);
            Assert.AreSame(first, read.Body);
        }
    }

    [TestMethod]
    public void CustomSerializersMustPreserveOwnedFramesBeforeAcceptingCompressedValues()
    {
        Assert.ThrowsExactly<NotSupportedException>(() => SerializerRegistration.FieldsFor<IBook>(new Unsupported()));
        var processor = new EncryptedStorageFieldProcessor<IBook>(new EncryptionNone(), null);
        var book = new Book { Body = "original" };
        var row = new FileObjectEnvelope<IBook> { EnvelopeCacheKey = "id", VersionTag = "1", ObjectInstance = book };
        processor.PrepareForStorage(book, row);
        var wire = IStorageFieldTableSerializer.Export(row.EncryptedFields);
        var restored = new FileObjectEnvelope<IBook> { EnvelopeCacheKey = "id", VersionTag = "1",
            EncryptedFields = IStorageFieldTableSerializer.Import(wire) };
        Array.Clear(wire.Single().Value.Ciphertext);
        Assert.AreEqual("original", processor.WrapForRead(new Book(), restored).Body);
        Assert.AreEqual("original", processor.WrapForRead(book, row).Body);
    }

    private sealed class Unsupported : IObjectSerializer<IBook>
    {
        public byte[] Serialize(IObjectEnvelope<IBook> envelope) => throw new AssertFailedException();
        public IObjectEnvelope<IBook> Deserialize(byte[] data) => throw new AssertFailedException();
    }

    public interface IBook : IStoredContract<IBook>
    {
        [CompressedStorageField] string? Body { get; set; }
    }
    public sealed class Book : IBook
    {
        public string? Body { get; set; }
        public IObjectEnvelope<IBook>? Envelope { get; private set; }
    }

    private sealed class Unavailable : IStorageCompressor
    {
        public byte CodecId => 2;
        public byte[] Compress(ReadOnlyMemory<byte> input) => throw new AssertFailedException();
        public void Decompress(ReadOnlyMemory<byte> input, Span<byte> destination) => throw new AssertFailedException();
    }
}
