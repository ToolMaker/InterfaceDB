// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class ProtectedCatalogTests
{
    [TestMethod]
    public void CheckpointTextUsesIndependentBoundedFramesWhenSmaller()
    {
        string body = string.Concat(Enumerable.Repeat("🐇 woodland café ", 2000));
        var document = new SearchDocument(body, ["WOODLAND"], [1, 0], null);
        long size = System.Text.Encoding.UTF8.GetByteCount(body);
        long remaining = size;
        var compressed = CompressedIndexDocument.ForStorage(document, ref remaining);
        Assert.AreEqual(0L, remaining);
        Assert.IsNull(compressed.Document.Scalar);
        Assert.IsNotNull(compressed.Text);
        Assert.IsLessThan(size / 10, (long)compressed.Text.Length);
        var extra = CompressedIndexDocument.ForStorage(document, ref remaining);
        Assert.AreSame(document, extra.Document);
        Assert.IsNull(extra.Text);
        var restored = compressed.Open(ref size);
        Assert.AreEqual(document, restored);
        Assert.AreEqual(0L, size);
        Assert.ThrowsExactly<InvalidDataException>(() => compressed.Open(ref size));
        Assert.ThrowsExactly<InvalidDataException>(() => (compressed with { Document = document }).Open(ref size));
        compressed.Text[^1] ^= 1;
        long room = CompressedIndexDocument.ExpansionBudget;
        Assert.ThrowsExactly<InvalidDataException>(() => compressed.Open(ref room));
    }

    [TestMethod]
    public async Task PrivateCatalogRequiresItsBindingAndNeverStagesPlaintext()
    {
        var scratch = OperatingSystem.IsWindows() ? @"C:\Temp\InterfaceDB-ProtectedCatalog"
            : Path.Combine(Path.GetTempPath(), "InterfaceDB-ProtectedCatalog");
        Directory.CreateDirectory(scratch);
        var path = Path.Combine(scratch, Guid.NewGuid().ToString("N") + ".idbsidx");
        var binding = RandomNumberGenerator.GetBytes(32);
        var schema = RandomNumberGenerator.GetBytes(32);
        var type = typeof(ProtectedCatalogTests);
        var identity = new SearchIndexStorageIdentity(1, RandomNumberGenerator.GetBytes(32));
        var keys = new LocalKeys();
        var aes = new AesGcmEncryptor(keys);
        var correct = new SearchIndexProtection(aes, binding);
        var other = new SearchIndexProtection(aes, RandomNumberGenerator.GetBytes(32));
        var values = new SearchDocument("private original", ["PRIVATE", "ORIGINAL"], [1f, 0f], null);
        var row = new SearchIndexCatalogRecord("private-key", type.AssemblyQualifiedName!, [values], binding, [], []);
        IReadOnlyList<LoadedSearchIndexCatalogRecord>? Load(IIndexCatalogProtection protection) =>
            PersistentSearchIndexCatalog.TryLoad(path, identity, schema, [typeof(SearchDocument)],
                _ => new(type, binding, []), protection);
        ValueTask Save(IIndexCatalogProtection protection) => PersistentSearchIndexCatalog.WriteAsync(path,
            identity, schema, [typeof(SearchDocument)], [row], protection: protection);
        try
        {
            Assert.IsNull(Load(correct));
            await Save(correct);
            byte[] bytes = File.ReadAllBytes(path);
            Assert.IsTrue(bytes.AsSpan().StartsWith("IDBE"u8));
            Assert.AreEqual(-1, bytes.AsSpan().IndexOf("private"u8));
            Assert.AreEqual(-1, bytes.AsSpan().IndexOf("ORIGINAL"u8));
            Assert.IsNull(Load(other));
            var restored = (SearchDocument)Load(correct)!.Single().ContractValues.Single()!;
            Assert.AreEqual(values.Scalar, restored.Scalar);
            CollectionAssert.AreEqual(values.Words, restored.Words);
            CollectionAssert.AreEqual(values.Vector, restored.Vector);
            keys.Offline = true;
            Assert.ThrowsExactly<FileNotFoundException>(() => Load(correct));
            await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => Save(correct).AsTask());
            keys.Offline = false;
            var interrupted = new Interrupted(path);
            await Assert.ThrowsExactlyAsync<CryptographicException>(() => Save(interrupted).AsTask());
            Assert.IsTrue(interrupted.SawEmptyFile);
            Assert.IsEmpty(Directory.GetFiles(scratch, Path.GetFileName(path) + ".creating-*"));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
            foreach (int length in new[] { 0, 8, 48, bytes.Length - 1 })
            {
                File.WriteAllBytes(path, bytes[..length]);
                Assert.IsNull(Load(correct));
            }
        }
        finally { File.Delete(path); }
    }

    private sealed class LocalKeys : IKeyProvider
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        internal bool Offline;
        public ReadOnlyMemory<byte> GetCurrentKey() => Offline ? throw new FileNotFoundException("Key unavailable.") : _key;
    }

    private sealed class Interrupted(string path) : IIndexCatalogProtection
    {
        internal bool SawEmptyFile;
        public byte[] Protect(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> schema)
        {
            var staging = Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".creating-*").Single();
            SawEmptyFile = new FileInfo(staging).Length == 0 && plaintext.IndexOf("private-key"u8) >= 0;
            throw new CryptographicException("Interrupted protection.");
        }
        public EncryptionDecryptionResult? TryOpen(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> schema)
            => throw new AssertFailedException();
    }
}
