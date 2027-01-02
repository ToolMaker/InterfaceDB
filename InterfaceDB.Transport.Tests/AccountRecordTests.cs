// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using System.Text.Json;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Accounts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class NativeAccountTransportTests
{
    private sealed class CredentialJournal(bool atomic) : IEncodedEnvelopeStore
    {
        public readonly Dictionary<string, byte[]> Data = new(StringComparer.Ordinal);
        public int Writes, Bytes;
        public int FailOnWrite = -1;
        public EncodedStoreCapabilities Capabilities => EncodedStoreCapabilities.Read | EncodedStoreCapabilities.Write |
            EncodedStoreCapabilities.DurableCommits | (atomic ? EncodedStoreCapabilities.AtomicBatch : 0);

        public ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (request.Command == EncodedStoreCommand.Get)
            {
                var value = Data.GetValueOrDefault(request.Key!);
                return ValueTask.FromResult(new EncodedStoreResponse { Found = value is not null, Payload = value });
            }
            if (request.Command == EncodedStoreCommand.Put) Put(request.Key!, request.Payload!);
            else if (request.Command == EncodedStoreCommand.ApplyBatch && atomic)
            {
                Assert.AreEqual(4, request.Mutations!.Length);
                foreach (var change in request.Mutations) Put(change.Key, change.Payload!);
            }
            else throw new AssertFailedException(request.Command.ToString());
            return ValueTask.FromResult(new EncodedStoreResponse { AffectedCount = request.Mutations?.Length ?? 1 });
        }

        private void Put(string key, byte[] value)
        {
            if (++Writes == FailOnWrite) throw new IOException("Simulated publication failure");
            Data[key] = value;
            Bytes += value.Length;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static DatabaseAccount Account(int n) => new(Guid.NewGuid().ToString("N"), $"user{n:D6}", "test-hash",
        ["reader"], new() { ["team"] = ["data"] });

    private sealed class BoundedJournal(int maximumItems, int maximumKeyBytes = 1024) : IEncodedStoreLimits, IEncodedEnvelopeStore
    {
        internal readonly CredentialJournal Data = new(false);
        public TransportLimits Limits { get; } = new()
        {
            MaximumBatchItems = maximumItems, MaximumKeyBytes = maximumKeyBytes, MaximumFrameBytes = 16_384, MaximumPayloadBytes = 8_192
        };
        internal int Batches;
        internal string? LastKey;
        public EncodedStoreCapabilities Capabilities => Data.Capabilities | EncodedStoreCapabilities.AtomicBatch;

        public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken token = default)
        {
            if (request.Command != EncodedStoreCommand.ApplyBatch)
            {
                if (request.Command == EncodedStoreCommand.Put)
                {
                    Assert.IsTrue(request.Payload!.Length <= Limits.MaximumPayloadBytes);
                    LastKey = request.Key;
                }
                return await Data.ExecuteAsync(request, token);
            }
            var changes = request.Mutations!;
            Assert.IsTrue(changes.Length > 0 && changes.Length <= Limits.MaximumBatchItems);
            var reserved = TransportValidation.FrameOverheadReserve + Limits.MaximumKeyBytes;
            Assert.IsTrue(reserved + changes.Sum(m => m.Key.Length + m.Payload!.Length +
                TransportValidation.RecordOverheadReserve) <= Limits.MaximumFrameBytes);
            Batches++;
            foreach (var change in changes)
            {
                LastKey = change.Key;
                await Data.PutAsync(change.Key, change.Payload!, token);
            }
            return new() { AffectedCount = changes.Length };
        }

        public ValueTask DisposeAsync() => Data.DisposeAsync();
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(64)]
    public async Task LegacyUpgradeRespectsPhysicalItemAndByteLimits(int maximumItems)
    {
        const string root = "idb-accounts-v1";
        await using var backing = new BoundedJournal(maximumItems);
        var encryptor = new AesGcmEncryptor(new Key(RandomNumberGenerator.GetBytes(32)));
        var old = Enumerable.Range(0, 131)
            .Select(i => Account(i) with { PasswordHash = new string('x', 1500) }).ToArray();
        backing.Data.Data.Add(root, encryptor.Encrypt(JsonSerializer.SerializeToUtf8Bytes(old),
            "InterfaceDB/native-credentials/v1/test"u8));
        await using (var accounts = await EncryptedDatabaseAccountStore.OpenAsync(backing, encryptor, "test"))
        {
            Assert.IsTrue(await accounts.TryUpdateAsync(old[0] with { SecurityVersion = 2 }, 1));
            Assert.AreEqual(root, backing.LastKey);
            Assert.AreEqual(maximumItems >= 4, backing.Batches > 0);
            Assert.IsTrue(await accounts.TryCreateAsync(Account(131), 200, false));
        }
        await using var reopened = await EncryptedDatabaseAccountStore.OpenAsync(backing, encryptor, "test");
        Assert.AreEqual(132, await reopened.CountAsync());
        Assert.AreEqual(2L, (await reopened.FindByIdAsync(old[0].Id))!.SecurityVersion);
        Assert.AreEqual(old[130].Username, (await reopened.FindByIdAsync(old[130].Id))!.Username);
    }

    [TestMethod]
    [DataRow(true, 100)]
    [DataRow(true, 5_000)]
    [DataRow(false, 100)]
    public async Task AccountMutationIsBoundedAndReopensAcrossDirectoryLevels(bool atomic, int count)
    {
        var backing = new CredentialJournal(atomic);
        var encryptor = new AesGcmEncryptor(new Key(RandomNumberGenerator.GetBytes(32)));
        var first = Account(0);
        var last = Account(count);
        foreach (var pass in new[] { 0, 1 })
        {
            await using var store = await EncryptedDatabaseAccountStore.OpenAsync(backing, encryptor, "test");
            if (pass == 0)
            {
                Assert.IsTrue(await store.TryCreateAsync(first, 10_000, false));
                for (int i = 1; i < count; i++) Assert.IsTrue(await store.TryCreateAsync(Account(i), 10_000, false));
                backing.Writes = backing.Bytes = 0;
                Assert.IsTrue(await store.TryCreateAsync(last, 10_000, false));
                Assert.AreEqual(4, backing.Writes);
                Assert.IsLessThan(4096, backing.Bytes);
                backing.Writes = backing.Bytes = 0;
                Assert.IsTrue(await store.TryUpdateAsync(first with { SecurityVersion = 2, Disabled = true }, 1));
                Assert.IsFalse(await store.TryUpdateAsync(first with { SecurityVersion = 2 }, 1));
                Assert.AreEqual(4, backing.Writes);
                Assert.IsLessThan(4096, backing.Bytes);
            }
            Assert.AreEqual(count + 1, await store.CountAsync());
            Assert.AreEqual(last.Id, (await store.FindByUsernameAsync(last.Username))!.Id);
            var saved = (await store.FindByIdAsync(first.Id))!;
            Assert.IsTrue(saved.Disabled);
            Assert.AreEqual(2L, saved.SecurityVersion);
            saved.Claims["team"][0] = "edited";
            Assert.AreEqual("data", (await store.FindByIdAsync(first.Id))!.Claims["team"][0]);
        }
    }

    [TestMethod]
    public async Task OversizeAtomicFrameUsesUnpublishedSlotsAndKeepsThePriorRootOnFailure()
    {
        await using var backing = new BoundedJournal(4, maximumKeyBytes: 4096);
        var encryptor = new AesGcmEncryptor(new Key(RandomNumberGenerator.GetBytes(32)));
        var initial = Account(0);
        // A full pair of directory pages and an individually valid, large account
        // exceed the remaining frame budget when sent as one transaction.
        var large = initial with { PasswordHash = new string('x', 7800), SecurityVersion = 2 };
        await using (var store = await EncryptedDatabaseAccountStore.OpenAsync(backing, encryptor, "test"))
        {
            Assert.IsTrue(await store.TryCreateAsync(initial, 4096, false));
            for (int i = 1; i < 4096; i++)
                Assert.IsTrue(await store.TryCreateAsync(Account(i), 4096, false));
            Assert.AreEqual(4096, backing.Batches);
            Assert.IsTrue(await store.TryUpdateAsync(large, 1));
            Assert.AreEqual(4096, backing.Batches);
            Assert.AreEqual("idb-accounts-v1", backing.LastKey);
            backing.Data.FailOnWrite = backing.Data.Writes + 4;
            await Assert.ThrowsExactlyAsync<IOException>(() => store.TryUpdateAsync(
                large with { SecurityVersion = 3 }, 2).AsTask());
        }
        backing.Data.FailOnWrite = 0;
        await using (var retry = await EncryptedDatabaseAccountStore.OpenAsync(backing, encryptor, "test"))
        {
            Assert.AreEqual(2L, (await retry.FindByIdAsync(initial.Id))!.SecurityVersion);
            Assert.IsTrue(await retry.TryUpdateAsync(initial with { SecurityVersion = 3 }, 2));
            Assert.AreEqual(4097, backing.Batches);
        }
        await using var final = await EncryptedDatabaseAccountStore.OpenAsync(backing, encryptor, "test");
        Assert.AreEqual(3L, (await final.FindByIdAsync(initial.Id))!.SecurityVersion);
    }

    [TestMethod]
    public async Task ChildKeysFitTheOriginalRootKeyBudget()
    {
        await using var backing = new BoundedJournal(4, maximumKeyBytes: "idb-accounts-v1".Length);
        var encryptor = new AesGcmEncryptor(new Key(RandomNumberGenerator.GetBytes(32)));
        await using var store = await EncryptedDatabaseAccountStore.OpenAsync(backing, encryptor, "test");
        Assert.IsTrue(await store.TryCreateAsync(Account(0), 10, false));
        Assert.IsTrue(backing.Data.Data.Keys.All(k => k.Length <= backing.Limits.MaximumKeyBytes));
    }

    [TestMethod]
    public async Task LegacyAccountMigrationPublishesTheRootLastAndRequiresEveryChild()
    {
        const string root = "idb-accounts-v1";
        var backing = new CredentialJournal(true);
        var encryptor = new AesGcmEncryptor(new Key(RandomNumberGenerator.GetBytes(32)));
        var old = new[] { Account(0), Account(1) };
        var original = encryptor.Encrypt(JsonSerializer.SerializeToUtf8Bytes(old), "InterfaceDB/native-credentials/v1/test"u8);
        backing.Data.Add(root, original);
        await using (var initial = await EncryptedDatabaseAccountStore.OpenAsync(backing, encryptor, "test"))
        {
            Assert.AreEqual(0, backing.Writes);
            backing.FailOnWrite = 3;
            await Assert.ThrowsExactlyAsync<IOException>(() => initial.TryCreateAsync(Account(2), 10, false).AsTask());
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => initial.CountAsync().AsTask());
            Assert.AreSame(original, backing.Data[root]);
        }
        await using (var retry = await EncryptedDatabaseAccountStore.OpenAsync(backing, encryptor, "test"))
        {
            Assert.AreEqual(2, await retry.CountAsync());
            Assert.IsTrue(await retry.TryCreateAsync(Account(2), 10, false));
        }
        await using (var recovered = await EncryptedDatabaseAccountStore.OpenAsync(backing, encryptor, "test"))
        {
            Assert.AreEqual(3, await recovered.CountAsync());
            Assert.AreEqual(old[1].Id, (await recovered.FindByUsernameAsync(old[1].Username))!.Id);
        }
        var slot = backing.Data.Keys.Single(k => k.StartsWith("idb-a2-0-00000", StringComparison.Ordinal));
        backing.Data.Remove(slot);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            EncryptedDatabaseAccountStore.OpenAsync(backing, encryptor, "test").AsTask());
    }

    [TestMethod]
    public async Task RejectInvalidInputBeforeItCanMakeTheCatalogueUnreadable()
    {
        var backing = new CredentialJournal(true);
        var encryptor = new AesGcmEncryptor(new Key(RandomNumberGenerator.GetBytes(32)));
        var account = Account(0);
        await using (var store = await EncryptedDatabaseAccountStore.OpenAsync(backing, encryptor, "test"))
        {
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                store.TryCreateAsync(account with { Id = "invalid" }, 10, false).AsTask());
            Assert.AreEqual(0, backing.Writes);
            Assert.IsTrue(await store.TryCreateAsync(account, 10, false));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                store.TryUpdateAsync(account with { PasswordHash = "", SecurityVersion = 2 }, 1).AsTask());
            Assert.AreEqual(4, backing.Writes);
        }
        await using var reopened = await EncryptedDatabaseAccountStore.OpenAsync(backing, encryptor, "test");
        Assert.AreEqual(1L, (await reopened.FindByIdAsync(account.Id))!.SecurityVersion);
    }

    [TestMethod]
    public async Task SinglePutStoreInterruptionKeepsTheLastVerifiedPermissions()
    {
        var backing = new CredentialJournal(false);
        var encryptor = new AesGcmEncryptor(new Key(RandomNumberGenerator.GetBytes(32)));
        var initial = Account(0);
        await using (var store = await EncryptedDatabaseAccountStore.OpenAsync(backing, encryptor, "test"))
        {
            Assert.IsTrue(await store.TryCreateAsync(initial, 10, false));
            backing.FailOnWrite = backing.Writes + 4;
            await Assert.ThrowsExactlyAsync<IOException>(() => store.TryUpdateAsync(
                initial with { SecurityVersion = 2, Roles = ["editor"] }, 1).AsTask());
        }
        await using var reopened = await EncryptedDatabaseAccountStore.OpenAsync(backing, encryptor, "test");
        CollectionAssert.AreEqual(initial.Roles, (await reopened.FindByIdAsync(initial.Id))!.Roles);
    }
}
