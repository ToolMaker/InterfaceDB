// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class EncryptedFieldMetadataCacheTests
{
    [TestMethod]
    public void FieldsUseTheSameValueCodecWhenStoredAndWhenEditedThroughAProxy()
    {
        var fields = new CountingFieldCodec();
        var processor = new EncryptedStorageFieldProcessor<ISecretRecord>(new AesGcmEncryptor(new FieldKey()),
            key => System.Text.Encoding.UTF8.GetBytes(key), fields);
        var value = new SecretRecord { Secret = "before", Number = 5 };
        var envelope = CreateEnvelope(value);
        processor.PrepareForStorage(value, envelope);
        var proxy = processor.WrapForRead(value, envelope);
        Assert.AreEqual("before", proxy.Secret);
        Assert.AreEqual(5, proxy.Number);
        proxy.Secret = null;
        proxy.Number = 0;
        Assert.IsNull(proxy.Secret);
        Assert.AreEqual(0, proxy.Number);
        Assert.AreEqual(4, fields.Writes);
        Assert.AreEqual(4, fields.Reads);
    }

    private sealed class CountingFieldCodec : IFieldValueCodec
    {
        internal int Writes { get; private set; }
        internal int Reads { get; private set; }

        public byte[] Encode(Type type, object? value)
        {
            Writes++;
            return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value, type);
        }

        public object? Decode(Type type, ReadOnlyMemory<byte> bytes)
        {
            Reads++;
            return System.Text.Json.JsonSerializer.Deserialize(bytes.Span, type);
        }

        public void Validate(Type type, ReadOnlyMemory<byte> bytes) => _ = Decode(type, bytes);
    }

    [TestMethod]
    public void SharedMetadataKeepsEachProxyCiphertextAndValuesIndependent()
    {
        var processor = new EncryptedStorageFieldProcessor<ISecretRecord>(new AesGcmEncryptor(new FieldKey()),
            key => System.Text.Encoding.UTF8.GetBytes(key));
        var first = new SecretRecord { Secret = "first", Number = 5 };
        var second = new SecretRecord { Secret = "second", Number = 8 };
        var firstEnvelope = CreateEnvelope(first);
        var secondEnvelope = CreateEnvelope(second);
        processor.PrepareForStorage(first, firstEnvelope);
        processor.PrepareForStorage(second, secondEnvelope);
        Assert.IsNull(first.Secret);
        Assert.IsNull(second.Secret);
        Assert.AreEqual(0, first.Number);
        Assert.AreEqual(0, second.Number);

        var firstProxy = processor.WrapForRead(first, firstEnvelope);
        var secondProxy = processor.WrapForRead(second, secondEnvelope);
        Assert.AreEqual("first", firstProxy.Secret);
        Assert.AreEqual("second", secondProxy.Secret);
        Assert.AreEqual(5, firstProxy.Number);
        Assert.AreEqual(8, secondProxy.Number);
        Assert.AreEqual(InterfaceDB.Engine.Caching.StorageObjectCacheMode.StrongObject,
            StorageObjectCachePolicy.ResolveObjectCacheMode(firstProxy, InterfaceDB.Engine.Storage.StoragePolicy.Default),
            "An encryption wrapper must preserve the implementation's cache attribute.");

        firstProxy.Secret = "changed";
        firstProxy.Number = 12;
        Assert.AreEqual("changed", firstProxy.Secret);
        Assert.AreEqual(12, firstProxy.Number);
        Assert.AreEqual("second", secondProxy.Secret);
        Assert.IsNull(first.Secret);
        Assert.AreEqual(0, first.Number);

        var metadata = typeof(EncryptedStorageDispatchProxy<ISecretRecord>)
            .GetField("_definitions", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.AreSame(metadata.GetValue(firstProxy), metadata.GetValue(secondProxy));
        Assert.AreSame(first, processor.PrepareForStorage(firstProxy, firstEnvelope));
        Assert.AreEqual("changed", firstProxy.Secret);
    }

    [TestMethod]
    public void DifferentRuntimeTypesRetainExplicitInterfacePropertyResolution()
    {
        var processor = new EncryptedStorageFieldProcessor<ISecretRecord>(new AesGcmEncryptor(new FieldKey()),
            key => System.Text.Encoding.UTF8.GetBytes(key));
        for (var iteration = 0; iteration < 3; iteration++)
        {
            foreach (ISecretRecord entity in new ISecretRecord[] { new SecretRecord(), new ExplicitSecretRecord() })
            {
                entity.Secret = "value-" + iteration;
                entity.Number = iteration;
                var envelope = CreateEnvelope(entity);
                processor.PrepareForStorage(entity, envelope);
                Assert.IsNull(entity.Secret);
                var proxy = processor.WrapForRead(entity, envelope);
                Assert.AreEqual("value-" + iteration, proxy.Secret);
                Assert.AreEqual(iteration, proxy.Number);
            }
        }
    }

    private static IObjectEnvelope<ISecretRecord> CreateEnvelope(ISecretRecord instance)
        => new FileObjectEnvelope<ISecretRecord> { EnvelopeCacheKey = Guid.NewGuid().ToString(), VersionTag = "1.0.0", ObjectInstance = instance };

    public interface ISecretRecord : IStoredContract<ISecretRecord>
    {
        [EncryptedStorageField]
        string? Secret { get; set; }
        [EncryptedStorageField]
        int Number { get; set; }
    }

    [StorageCached]
    private sealed class SecretRecord : ISecretRecord
    {
        public string? Secret { get; set; }
        public int Number { get; set; }
        public IObjectEnvelope<ISecretRecord>? Envelope { get; private set; }
    }

    private sealed class ExplicitSecretRecord : ISecretRecord
    {
        string? ISecretRecord.Secret { get; set; }
        int ISecretRecord.Number { get; set; }
        public IObjectEnvelope<ISecretRecord>? Envelope { get; private set; }
    }

    private sealed class FieldKey : IKeyProvider
    {
        public ReadOnlyMemory<byte> GetCurrentKey() => new byte[32];
    }
}
