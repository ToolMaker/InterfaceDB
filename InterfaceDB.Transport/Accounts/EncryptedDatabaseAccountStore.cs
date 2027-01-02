// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Networking.Tcp.Accounts;

/// <summary>
/// Encrypted credential catalogue on a dedicated, exclusively owned durable store. Never register
/// this backing store as a TCP alias. Writes publish the new snapshot only after durable acknowledgement.
/// </summary>
public sealed class EncryptedDatabaseAccountStore : IDatabaseAccountStore
{
    private readonly IAccountRecords _records;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly record struct Entry(int Position, DatabaseAccount Value);
    private readonly Dictionary<string, Entry> _accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    private bool _disposed;

    private EncryptedDatabaseAccountStore(IAccountRecords records) => _records = records;

    private static void Validate(DatabaseAccount account)
    {
        if (account is null || !Guid.TryParseExact(account.Id, "N", out _) || account.SecurityVersion < 1
            || account.Username != AccountCredentialValidation.NormalizeUsername(account.Username)
            || string.IsNullOrWhiteSpace(account.PasswordHash) || account.Roles is null || account.Claims is null
            || account.Claims.Values.Any(static values => values is null))
            throw new InvalidDataException("Invalid credential catalogue.");
    }

    private void Restore(DatabaseAccount account)
    {
        Validate(account);
        if (!_accounts.TryAdd(account.Id, new(_accounts.Count, account)) || !_names.TryAdd(account.Username, account.Id))
            throw new InvalidDataException("Duplicate credential in catalogue.");
    }

    public static async ValueTask<EncryptedDatabaseAccountStore> OpenAsync(IEncodedEnvelopeStore store, IContextualEncryptor encryptor,
        string authority, int maximumBytes = 16 * 1024 * 1024, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store); ArgumentNullException.ThrowIfNull(encryptor);
        if (string.IsNullOrWhiteSpace(authority) || maximumBytes is < 4096 or > 32 * 1024 * 1024
            || (store.Capabilities & (EncodedStoreCapabilities.Read | EncodedStoreCapabilities.Write | EncodedStoreCapabilities.DurableCommits))
                != (EncodedStoreCapabilities.Read | EncodedStoreCapabilities.Write | EncodedStoreCapabilities.DurableCommits))
            throw new ArgumentException("Credential storage requires durable reads/writes, an authority and bounded storage.");
        var records = new EncryptedAccountRecords(store, encryptor, authority, maximumBytes);
        var result = new EncryptedDatabaseAccountStore(records);
        try
        {
            await records.LoadAsync(result.Restore, cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch
        {
            await result.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
    public async ValueTask<DatabaseAccount?> FindByUsernameAsync(string username, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { Check(); return _names.TryGetValue(username, out var id) ? Copy(_accounts[id].Value) : null; }
        finally { _gate.Release(); }
    }
    public async ValueTask<int> CountAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { Check(); return _accounts.Count; }
        finally { _gate.Release(); }
    }
    public async ValueTask<DatabaseAccount?> FindByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { Check(); return _accounts.TryGetValue(id, out var account) ? Copy(account.Value) : null; }
        finally { _gate.Release(); }
    }
    public async ValueTask<bool> TryCreateAsync(DatabaseAccount account, int maximumAccounts, bool onlyIfEmpty, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Check();
            if (_accounts.Count >= maximumAccounts || (onlyIfEmpty && _accounts.Count != 0)
                || _accounts.ContainsKey(account.Id) || _names.ContainsKey(account.Username)) return false;
            Validate(account);
            var entry = new Entry(_accounts.Count, Copy(account));
            await _records.SaveAsync(entry.Position, entry.Value, cancellationToken).ConfigureAwait(false);
            _accounts.Add(account.Id, entry);
            _names.Add(account.Username, account.Id); return true;
        }
        finally { _gate.Release(); }
    }
    public async ValueTask<bool> TryUpdateAsync(DatabaseAccount account, long expectedSecurityVersion, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Check();
            if (!_accounts.TryGetValue(account.Id, out var old) || old.Value.SecurityVersion != expectedSecurityVersion
                || account.SecurityVersion != checked(expectedSecurityVersion + 1) || old.Value.Username != account.Username) return false;
            Validate(account);
            var entry = new Entry(old.Position, Copy(account));
            await _records.SaveAsync(entry.Position, entry.Value, cancellationToken).ConfigureAwait(false);
            _accounts[account.Id] = entry;
            return true;
        }
        finally { _gate.Release(); }
    }
    // Roles and claim arrays are mutable. Isolate them at the store boundary in
    // O(grants on this account), without cloning unrelated credentials.
    private static DatabaseAccount Copy(DatabaseAccount account) => account with
        { Roles = account.Roles.ToArray(), Claims = account.Claims.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal) };
    private void Check()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_records.RequiresReopen) throw new InvalidOperationException("The credential store requires controlled reopen after an uncertain write.");
    }
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            _accounts.Clear();
            _names.Clear();
            _records.Dispose();
        }
        finally { _gate.Release(); }
    }
}
