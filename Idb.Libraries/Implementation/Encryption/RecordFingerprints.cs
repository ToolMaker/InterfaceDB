// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using System.Text;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;

namespace InterfaceDB.Security.Encryption;

/// <summary>Computes opaque anchor keys independently of the serialization format.</summary>
public static class RecordFingerprints
{
    /// <summary>For an explicitly authenticated offline baseline. Provider is file, segment-core or atlas-core.</summary>
    public static RecordFingerprint Create<T>(
        IDbContractConfigDto<T> configuration, string provider, string version, string physicalKey, byte[]? storedBytes)
        where T : class, IStoredContract<T>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        var context = StorageEncryptionContext.Create(configuration, provider, physicalKey);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("InterfaceDB.CurrentRecord.v1"u8);
        hash.AppendData(context);
        hash.AppendData(Encoding.UTF8.GetBytes(version));
        return new(Convert.ToHexString(hash.GetHashAndReset()), Digest(storedBytes));
    }

    internal static string? Digest(byte[]? bytes) =>
        bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes));

}

/// <summary>
/// Operates at the committed-byte boundary. Cached copies, edit baselines and historical
/// notification snapshots are checked when captured, never reclassified as current reads.
/// </summary>
internal sealed class RecordProtection<T> where T : class, IStoredContract<T>
{
    private readonly IDbContractConfigDto<T> _config;
    private readonly string _provider;
    private readonly string _version;
    private readonly IRecordRollbackAnchor _anchor;
    private int _faulted;

    internal void ThrowIfFaulted()
    {
        if (Volatile.Read(ref _faulted) != 0)
            throw new CryptographicException("This repository requires recovery after an unconfirmed rollback anchor update.");
    }

    private RecordProtection(IDbContractConfigDto<T> config, string provider, IRecordRollbackAnchor anchor)
    {
        _config = config;
        _provider = provider;
        _anchor = anchor;
        _version = string.IsNullOrWhiteSpace(config.ActiveVersion) ? "1.0.0" : config.ActiveVersion;
        anchor.ValidateStorageRoot(config.DataRoot ?? throw new InvalidOperationException("Storage root is required."));
    }

    internal static RecordProtection<T>? For(IDbContractConfigDto<T> config, string provider, StoragePolicy policy) =>
        RollbackPolicyRegistration.Select(config.StoragePolicy, policy).RollbackAnchor is { } anchor
            ? new(config, provider, anchor) : null;

    internal RecordFingerprint Fingerprint(string key, byte[]? bytes, string? version = null) =>
        RecordFingerprints.Create(_config, _provider, version ?? _version, key, bytes);

    internal async ValueTask<RecordFingerprint> VerifyAsync(string key, byte[]? bytes,
        CancellationToken token, string? version = null)
    {
        ThrowIfFaulted();
        var current = Fingerprint(key, bytes, version);
        try { await _anchor.VerifyAsync(current, token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // A missing witness is never a missing record, even in File paths
            // where FileNotFoundException normally means a concurrent delete.
            throw new CryptographicException("Unable to verify the independent record fingerprint.", error);
        }
        return current;
    }

    internal async ValueTask VerifyManyAsync(IReadOnlyList<RecordFingerprint> records, CancellationToken token)
    {
        ThrowIfFaulted();
        try { await _anchor.VerifyManyAsync(records, token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new CryptographicException("Unable to verify the independent record fingerprint.", error);
        }
    }

    internal ValueTask CommitAsync(RecordFingerprint previous, byte[]? payload) =>
        CommitAsync([new(previous, RecordFingerprints.Digest(payload))]);

    internal async ValueTask CommitAsync(IReadOnlyList<RecordFingerprintChange> changes)
    {
        // The provider has already committed. A failed independent acknowledgement
        // must also invalidate warm-cache access until recovery and a fresh open.
        try { await _anchor.CommitAsync(changes).ConfigureAwait(false); }
        catch (Exception error)
        {
            Volatile.Write(ref _faulted, 1);
            throw new RollbackAnchorCommitException(error);
        }
    }

    internal static string FileVersion(string path) =>
        Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(path))) ?? throw new InvalidDataException("Missing file version.");
}
