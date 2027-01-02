// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using System.Text;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class ContextBoundFieldTests
{
    private sealed class ForwardingEncryptor(IEncryptor inner) : IContextualEncryptor
    {
        public bool IsPassthrough => inner.IsPassthrough;
        public byte[] Encrypt(ReadOnlySpan<byte> plain, ReadOnlySpan<byte> associatedData) => throw new AssertFailedException();
        public byte[] Decrypt(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> associatedData) => throw new AssertFailedException();
        public EncryptionDecryptionResult DecryptWithMetadata(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> associatedData)
            => throw new AssertFailedException();
        public byte[] Encrypt(ReadOnlySpan<byte> plain) => inner.Encrypt(plain);
        public byte[] Decrypt(ReadOnlySpan<byte> cipher) => inner.Decrypt(cipher);
    }

    [TestMethod]
    public void ProtectedFieldsRejectADecoratedPassThroughBeforeAnyWrite()
    {
        IEncryptor provider = new ForwardingEncryptor(new EncryptionNone());
        Assert.IsTrue(provider.IsPassthrough);
        Assert.ThrowsExactly<InvalidOperationException>(() => Processor(provider));
        Assert.IsFalse(((IEncryptor)new AesGcmEncryptor(new Key())).IsPassthrough);
    }

    [TestMethod]
    public void FieldLifecycleCannotSilentlyOmitRepositoryContext()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new InterfaceDB.Repositories.Envelopes.EnvelopeLifecycle<ISecret>(
            () => new FileObjectEnvelope<ISecret> { EnvelopeCacheKey = "a", VersionTag = "1.0.0" }, new Identity(), new AesGcmEncryptor(new Key())));
    }

    [TestMethod]
    public async Task ConflictStrategyReadsIncomingFieldsAfterFinalIdentityAllocation()
    {
        var lifecycle = new InterfaceDB.Repositories.Envelopes.EnvelopeLifecycle<ISecret>(
            () => new FileObjectEnvelope<ISecret> { EnvelopeCacheKey = "", VersionTag = "1.0.0" }, new Identity(),
            new AesGcmEncryptor(new Key()), key => Encoding.UTF8.GetBytes("store:" + key));
        var candidate = await lifecycle.WrapAsync(new Secret { First = "first", Second = "second" });
        candidate.EnvelopeCacheKey = "a-1";
        candidate.Location = "a-1";
        var writes = new EnvelopeWriteCoordinator<ISecret>(new MonotonicRevisionTimestampGenerator(),
            new BinaryObjectSerializer<ISecret>(), lifecycle, new ReadingStrategy());
        var prepared = await writes.PrepareWithCurrentAsync(candidate, true, null,
            _ => ValueTask.FromResult<ISecret?>(null), CancellationToken.None);
        Assert.AreEqual("first", lifecycle.Unwrap(prepared).First);
    }

    private sealed class ReadingStrategy : IWriteConflictStrategy<ISecret>
    {
        public async ValueTask<EnvelopeWriteDecision<ISecret>> DecideAsync(EnvelopeWriteConflict<ISecret> context,
            CancellationToken cancellationToken = default)
        {
            Assert.AreEqual("first", (await context.ReadIncomingAsync(cancellationToken)).First);
            return new(true);
        }
    }
    private sealed class Identity : InterfaceDB.Repositories.Envelopes.IEnvelopeStorageIdentityFactory<ISecret>
    {
        public InterfaceDB.Contracts.StorageObjectCardinality ObjectCardinality
            => InterfaceDB.Contracts.StorageObjectCardinality.Multiple;
        public void InitEnvelope(IObjectEnvelope<ISecret> envelope)
        { envelope.EnvelopeCacheKey = "a"; envelope.Location = "a"; }
    }

    [TestMethod]
    [DataRow("record")] [DataRow("field")] [DataRow("repository")] [DataRow("missing")]
    public void PersistedSubstitutionIsRejected(string attack)
    {
        var encryptor = new AesGcmEncryptor(new Key());
        var fields = Processor(encryptor);
        var envelope = Save(fields, "a");
        var bytes = new BinaryObjectSerializer<ISecret>().Serialize(envelope);
        var stored = new BinaryObjectSerializer<ISecret>().Deserialize(bytes); // No runtime staging provenance.
        if (attack == "record") stored.EnvelopeCacheKey = "b";
        if (attack == "field") stored.EncryptedFields[nameof(ISecret.Second)] = stored.EncryptedFields[nameof(ISecret.First)];
        if (attack == "missing") stored.EncryptedFields.Remove(nameof(ISecret.First));
        if (attack == "repository") fields = Processor(encryptor, repository: "other");
        Assert.ThrowsExactly<CryptographicException>(() =>
        {
            var read = fields.WrapForRead(stored.ObjectInstance!, stored);
            _ = attack == "field" ? read.Second : read.First;
        });
    }

    [TestMethod]
    public void FinalPhysicalIdentityRebindAndProxyIdentityCapturePreserveValues()
    {
        var fields = Processor(new AesGcmEncryptor(new Key()));
        var envelope = Save(fields, "a");
        envelope.EnvelopeCacheKey = "a-1";
        fields.BindFields(envelope);
        var stored = new BinaryObjectSerializer<ISecret>().Deserialize(new BinaryObjectSerializer<ISecret>().Serialize(envelope));
        var read = fields.WrapForRead(stored.ObjectInstance!, stored);
        Assert.AreEqual("first", read.First);
        stored.EnvelopeCacheKey = "uncommitted-edit";
        Assert.AreEqual("first", read.First, "Editing envelope metadata must not redefine a proxy's original context.");
        read.First = null;
        Assert.IsNull(read.First);
    }

    [TestMethod]
    public void StandalonePayloadCannotSubstituteForARecordField()
    {
        var encryptor = new AesGcmEncryptor(new Key());
        var processor = Processor(encryptor);
        var stored = Save(processor, "a");
        stored.EncryptedFields[nameof(ISecret.First)] = new EncryptedFieldValue
        {
            Ciphertext = encryptor.Encrypt("other"u8),
            ProfileName = "default",
            PropertyTypeName = typeof(string).FullName!
        };
        Assert.ThrowsExactly<CryptographicException>(() => _ = processor.WrapForRead(stored.ObjectInstance!, stored).First);
    }

    private static EncryptedStorageFieldProcessor<ISecret> Processor(IEncryptor encryptor, string repository = "store")
        => new(encryptor, key => Encoding.UTF8.GetBytes(repository + ":" + key));
    private static IObjectEnvelope<ISecret> Save(EncryptedStorageFieldProcessor<ISecret> processor, string key)
    {
        var envelope = new FileObjectEnvelope<ISecret> { EnvelopeCacheKey = key, VersionTag = "1.0.0",
            ObjectInstance = new Secret { First = "first", Second = "second" } };
        processor.PrepareForStorage(envelope.ObjectInstance, envelope);
        return envelope;
    }
    private sealed class Key : IKeyProvider
    {
        private readonly byte[] _bytes = RandomNumberGenerator.GetBytes(32);
        public ReadOnlyMemory<byte> GetCurrentKey() => _bytes;
    }
    public interface ISecret : IStoredContract<ISecret>
    {
        [EncryptedStorageField] string? First { get; set; }
        [EncryptedStorageField] string? Second { get; set; }
    }
    public sealed class Secret : ISecret
    {
        public string? First { get; set; }
        public string? Second { get; set; }
        public IObjectEnvelope<ISecret>? Envelope { get; private set; }
    }
}
