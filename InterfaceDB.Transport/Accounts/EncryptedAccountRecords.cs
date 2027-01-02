// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Networking.Tcp.Accounts;

internal interface IAccountRecords : IDisposable
{
    bool RequiresReopen { get; }
    ValueTask LoadAsync(Action<DatabaseAccount> add, CancellationToken token);
    ValueTask SaveAsync(int position, DatabaseAccount account, CancellationToken token);
}

/// <summary>
/// Binds each encrypted record to its authority, position and parent-selected
/// version. Only the authoritative root can make staged records visible.
/// The account store serializes all calls and owns the in-memory lookup tables.
/// </summary>
internal sealed class EncryptedAccountRecords(IEncodedEnvelopeStore store, IContextualEncryptor encryptor,
    string authority, int maximumBytes) : IAccountRecords
{
    private const string Root = "idb-accounts-v1";
    private readonly byte[] _context = Encoding.UTF8.GetBytes("InterfaceDB/native-credentials/v1/" + authority);
    private readonly string _domain = FormattableString.Invariant($"InterfaceDB/native-credentials/v2/{authority.Length}/{authority}/");
    private readonly AccountDirectory _directory = new();
    private readonly bool _atomic = store.Capabilities.HasFlag(EncodedStoreCapabilities.AtomicBatch)
        && (store is not IEncodedStoreLimits bounded || bounded.Limits.MaximumBatchItems >= AccountDirectory.Depth + 1);
    private readonly List<int> _sizes = [];
    private List<DatabaseAccount>? _legacy;
    private long _total = 2; // Equivalent JSON byte budget, including array brackets and separators.
    public bool RequiresReopen { get; private set; }

    private byte[] Context(string key, AccountDirectory.Link link)
        => Encoding.UTF8.GetBytes(_domain + key + "/" + link.Version.ToString("N"));

    public async ValueTask LoadAsync(Action<DatabaseAccount> add, CancellationToken token)
    {
        CheckEncryptor();
        if (await store.GetAsync(Root, token).ConfigureAwait(false) is not { } stored) return;
        var plain = Decrypt(stored, _context);
        int count;
        try
        {
            if (!AccountDirectory.IsDirectory(plain))
            {
                // Existing arrays remain readable without any writes on open.
                LoadLegacy(plain, add, token);
                return;
            }
            count = _directory.Decode(AccountDirectory.Depth, 0, plain, 0);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }

        for (int level = AccountDirectory.Depth - 1; level >= 0; level--)
        {
            for (int slot = 0; slot < _directory.Size(level); slot++)
            {
                token.ThrowIfCancellationRequested();
                var link = _directory.At(level, slot);
                string key = link.Key(level, slot);
                var cipher = await store.GetAsync(key, token).ConfigureAwait(false) ?? throw Damaged();
                var bytes = Decrypt(cipher, Context(key, link));
                try
                {
                    if (level != 0) _directory.Decode(level, slot, bytes, count);
                    else
                    {
                        Track(bytes.Length);
                        add(JsonSerializer.Deserialize<DatabaseAccount>(bytes) ?? throw Damaged());
                    }
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
        }
        if (_sizes.Count != count) throw Damaged();
    }

    private void LoadLegacy(ReadOnlySpan<byte> plain, Action<DatabaseAccount> add, CancellationToken token)
    {
        var reader = new Utf8JsonReader(plain);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) throw Damaged();
        // Preserve original order by reference until the first mutation. The
        // reader already knows the encoded length. Serializing the entire set
        // again just to recover the old byte budget would double the work.
        _legacy = [];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            token.ThrowIfCancellationRequested();
            if (_legacy.Count == AccountDirectory.MaximumAccounts) throw Damaged();
            var start = reader.TokenStartIndex;
            var record = JsonSerializer.Deserialize<DatabaseAccount>(ref reader) ?? throw Damaged();
            add(record);
            Track(checked((int)(reader.BytesConsumed - start)));
            _legacy.Add(record);
        }
        if (reader.TokenType != JsonTokenType.EndArray || reader.Read()) throw Damaged();
    }

    // The store and encryptor are borrowed. Only our temporary migration
    // references need to be released when a legacy catalogue is closed.
    public void Dispose() => _legacy = null;

    private void Track(int length)
    {
        _total += length + (_sizes.Count == 0 ? 0 : 1);
        if (_total > maximumBytes) throw Damaged();
        _sizes.Add(length);
    }

    public async ValueTask SaveAsync(int position, DatabaseAccount account, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(account);
        try
        {
            bool append = position == _sizes.Count;
            long total = _total + bytes.Length + (append ? position > 0 ? 1 : 0 : -_sizes[position]);
            if (total > maximumBytes - 512 || position >= AccountDirectory.MaximumAccounts)
                throw new AccountStoreCapacityException();
            token.ThrowIfCancellationRequested();

            // The mutable directory is private to this gate. On any failure after
            // staging begins, reopen from the last published root before serving
            // another request, including after a lost acknowledgement.
            RequiresReopen = true;
            if (_legacy is { } legacy)
            {
                await UpgradeAsync(legacy, position, bytes, token).ConfigureAwait(false);
                _legacy = null;
            }
            else await UpdateAsync(position, bytes, token).ConfigureAwait(false);

            if (append) _sizes.Add(bytes.Length);
            else _sizes[position] = bytes.Length;
            _total = total;
            RequiresReopen = false;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async ValueTask UpdateAsync(int position, byte[] bytes, CancellationToken token)
    {
        var mutations = new EncodedMutation[AccountDirectory.Depth + 1];
        PrepareUpdate(mutations, position, bytes, _atomic);
        if (_atomic)
        {
            if (store is not IEncodedStoreLimits bounded ||
                TransportValidation.MeasureBatch(mutations).Bytes + bounded.Limits.MaximumKeyBytes <= bounded.Limits.MaximumFrameBytes)
            {
                await store.ApplyBatchAsync(mutations, token).ConfigureAwait(false);
                return;
            }
            // No write has started. Reuse the same array and serialized account.
            // The ciphertext is bound to each key, so only this exceptional case
            // must seal the four records again with unpublished child keys.
            PrepareUpdate(mutations, position, bytes, atomic: false);
        }
        foreach (var record in mutations)
            await store.PutAsync(record.Key, record.Payload!, token).ConfigureAwait(false);
    }

    private void PrepareUpdate(EncodedMutation[] mutations, int position, byte[] bytes, bool atomic)
    {
        mutations[0] = EncryptChild(0, position, bytes, atomic);
        for (int level = 1; level < AccountDirectory.Depth; level++)
        {
            position /= AccountDirectory.Width;
            mutations[level] = EncryptPage(level, position, atomic);
        }
        mutations[^1] = EncryptPage(AccountDirectory.Depth, 0, atomic);
    }

    // First edit of an old catalogue only. Children have their own namespace,
    // so an interruption before the final put leaves the entire old array live.
    private async ValueTask UpgradeAsync(IReadOnlyList<DatabaseAccount> legacy, int changed, byte[] replacement, CancellationToken token)
    {
        var limits = _atomic ? (store as IEncodedStoreLimits)?.Limits : null;
        var count = Math.Max(legacy.Count, changed + 1);
        for (int level = 0; level < AccountDirectory.Depth; level++)
        {
            await StageAsync(count, level, limits, legacy, changed, replacement, token).ConfigureAwait(false);
            count = (count + AccountDirectory.Width - 1) / AccountDirectory.Width;
        }
        var root = EncryptPage(AccountDirectory.Depth, 0, _atomic);
        await store.PutAsync(root.Key, root.Payload!, token).ConfigureAwait(false);
    }

    // O(accounts) once, at most one bounded frame in flight. Keep the root
    // out of all staging batches. A store without advertised limits keeps
    // the single-put path, even when it supports atomic four-record edits.
    private async ValueTask StageAsync(int count, int level, TransportLimits? limits,
        IReadOnlyList<DatabaseAccount> legacy, int changed, byte[] replacement, CancellationToken token)
    {
        var capacity = Math.Min(limits?.MaximumBatchItems ?? 1, AccountDirectory.Width);
        var budget = limits is null ? 0 :
            limits.MaximumFrameBytes - TransportValidation.FrameOverheadReserve - limits.MaximumKeyBytes;
        EncodedMutation[]? batch = null;
        int used = 0, available = budget;
        for (int index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var row = level == 0 ? PrepareAccount(index) : EncryptPage(level, index, _atomic);
            // Keys are ASCII. Charge the same per-item reserve as the journal.
            var length = row.Key.Length + row.Payload!.Length + TransportValidation.RecordOverheadReserve;
            if (used > 0 && length > available)
            {
                // The wire contract requires an exact-length array. Shrink
                // only the uncommon partial frame, never a full batch.
                Array.Resize(ref batch, used);
                await store.ApplyBatchAsync(batch, token).ConfigureAwait(false);
                batch = null;
                used = 0;
                available = budget;
            }
            if (capacity == 1 || length > budget || (batch is null && index == count - 1))
            {
                await store.PutAsync(row.Key, row.Payload, token).ConfigureAwait(false);
                continue;
            }
            batch ??= new EncodedMutation[Math.Min(capacity, count - index)];
            batch[used++] = row;
            available -= length;
            if (used != batch.Length) continue;
            await store.ApplyBatchAsync(batch, token).ConfigureAwait(false);
            batch = null;
            used = 0;
            available = budget;
        }

        EncodedMutation PrepareAccount(int slot)
        {
            if (slot == changed) return EncryptChild(0, slot, replacement, _atomic);
            var plain = JsonSerializer.SerializeToUtf8Bytes(legacy[slot]);
            try { return EncryptChild(0, slot, plain, _atomic); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
    }

    private EncodedMutation EncryptPage(int level, int position, bool atomic)
    {
        var plain = _directory.Encode(level, position);
        try
        {
            return level == AccountDirectory.Depth
                ? new(Root, Encrypt(plain, _context)) : EncryptChild(level, position, plain, atomic);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private EncodedMutation EncryptChild(int level, int position, byte[] plain, bool atomic)
    {
        var link = _directory.Advance(level, position, atomic);
        string key = link.Key(level, position);
        return new(key, Encrypt(plain, Context(key, link)));
    }

    private byte[] Encrypt(byte[] plain, byte[] context)
    {
        var cipher = encryptor.Encrypt(plain, context);
        return cipher.Length <= maximumBytes ? cipher : throw new AccountStoreCapacityException();
    }

    private byte[] Decrypt(byte[] cipher, byte[] context)
    {
        if (cipher.Length > maximumBytes) throw Damaged();
        var plain = encryptor.Decrypt(cipher, context);
        if (plain.Length <= maximumBytes) return plain;
        CryptographicOperations.ZeroMemory(plain);
        throw Damaged();
    }

    private static InvalidDataException Damaged() => new("Missing, invalid or oversized credential data.");

    private void CheckEncryptor()
    {
        var probe = RandomNumberGenerator.GetBytes(32);
        var cipher = encryptor.Encrypt(probe, _context);
        if (cipher.AsSpan().SequenceEqual(probe)) throw new CryptographicException("Credential encryption is required.");
        var decoded = encryptor.Decrypt(cipher, _context);
        try { if (!decoded.AsSpan().SequenceEqual(probe)) throw new CryptographicException("Credential encryption self-check failed."); }
        finally { CryptographicOperations.ZeroMemory(decoded); }
        try { CryptographicOperations.ZeroMemory(encryptor.Decrypt(cipher, "different-account-store"u8)); }
        catch (CryptographicException) { return; }
        throw new CryptographicException("Credential encryption must authenticate its storage context.");
    }
}
