// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;

namespace InterfaceDB.Security.Encryption;

/// <summary>
/// A trusted, independently protected record of current payloads. The store must
/// survive rollback of the database. Never bootstrap an unknown entry on a read.
/// </summary>
public interface IRecordRollbackAnchor
{
    /// <summary>Validate separation from the untrusted storage tree at registration time.</summary>
    void ValidateStorageRoot(string storageRoot) { }

    /// <summary>Reject a mismatch, including an unregistered non-empty payload. Never change state here.</summary>
    void Verify(RecordFingerprint current);

    /// <summary>
    /// Atomically replace all fingerprints, after comparing each previous value.
    /// Return only after independent durable acknowledgement. A null current
    /// digest denotes absence. An absent record can only be added by a trusted write.
    /// </summary>
    void Commit(IReadOnlyList<RecordFingerprintChange> changes);

    /// <summary>Wait for a current verification without blocking an asynchronous repository on contention.</summary>
    ValueTask VerifyAsync(RecordFingerprint current, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Verify(current);
        return ValueTask.CompletedTask;
    }

    /// <summary>Verify every requested payload and absence. Implementations may share a single read lease.</summary>
    async ValueTask VerifyManyAsync(IReadOnlyList<RecordFingerprint> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        foreach (var current in records)
            await VerifyAsync(current, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Confirm the complete durable change. Caller cancellation cannot undo the provider commit.</summary>
    ValueTask CommitAsync(IReadOnlyList<RecordFingerprintChange> changes)
    {
        Commit(changes);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Opaque SHA-256 identifiers in uppercase hex. A null payload digest denotes absence.</summary>
public readonly record struct RecordFingerprint(string ContextDigest, string? PayloadDigest);

/// <summary>Compare-and-replace for one committed physical record, including deletes and rotations.</summary>
public readonly record struct RecordFingerprintChange(RecordFingerprint Previous, string? NewPayloadDigest);

/// <summary>Stored data did not match the independent witness. No contents or key identifiers are exposed.</summary>
public sealed class RecordRollbackException() : CryptographicException(
    "The stored record does not match its trusted fingerprint. Check the data and independent anchor before recovery.");

/// <summary>The store committed, but the independent witness did not confirm. Reconcile before retrying.</summary>
public sealed class RollbackAnchorCommitException(Exception inner) : CryptographicException(
    "Data was committed but the trusted fingerprint could not be confirmed. Stop writes and reconcile before retrying.", inner);
