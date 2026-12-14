using System.Security.Cryptography;
using System.Text;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Serialization;

namespace Idb.Libraries.Implementation.Encryption;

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

    internal RecordFingerprint Verify(string key, byte[]? bytes, string? version = null)
    {
        ThrowIfFaulted();
        var current = RecordFingerprints.Create(_config, _provider, version ?? _version, key, bytes);
        try { _anchor.Verify(current); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // A missing witness is never a missing record, even in File paths
            // where FileNotFoundException normally means a concurrent delete.
            throw new CryptographicException("Unable to verify the independent record fingerprint.", error);
        }
        return current;
    }

    internal void Commit(RecordFingerprint previous, byte[]? payload) =>
        Commit([new(previous, RecordFingerprints.Digest(payload))]);

    internal void Commit(IReadOnlyList<RecordFingerprintChange> changes)
    {
        // The provider has already committed. A failed independent acknowledgement
        // must also invalidate warm-cache access until recovery and a fresh open.
        try { _anchor.Commit(changes); }
        catch (Exception error)
        {
            Volatile.Write(ref _faulted, 1);
            throw new RollbackAnchorCommitException(error);
        }
    }

    internal static string FileVersion(string path) =>
        Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(path))) ?? throw new InvalidDataException("Missing file version.");
}
