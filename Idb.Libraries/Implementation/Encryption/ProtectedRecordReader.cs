// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Repositories.Envelopes;

namespace InterfaceDB.Security.Encryption;

/// <summary>Validates owned raw records while the same key gates that publish commits are held.
/// No guard escapes into application enumeration, serializer callbacks or notifications.</summary>
internal sealed class ProtectedRecordReader<T, TRecord>(
    RecordProtection<T> protection,
    EnvelopeWriteCoordinator<T> coordinator,
    Func<string, CancellationToken, ValueTask<byte[]?>> read,
    Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyList<TRecord>>> readMany,
    Func<TRecord, (string Key, byte[] Payload)> unpack)
    where T : class, IStoredContract<T>
{
    internal async ValueTask<byte[]?> ReadAsync(string key, CancellationToken token)
    {
        using var guard = await coordinator.AcquireAsync(key, token).ConfigureAwait(false);
        var bytes = await read(key, token).ConfigureAwait(false);
        await protection.VerifyAsync(key, bytes, token).ConfigureAwait(false);
        return bytes;
    }

    internal async ValueTask<IReadOnlyList<TRecord>> ReadManyAsync(IReadOnlyList<string> keys, CancellationToken token)
    {
        using var guard = await coordinator.AcquireAsync(keys, token).ConfigureAwait(false);
        var records = await readMany(keys, token).ConfigureAwait(false);
        var pending = new HashSet<string>(keys, StringComparer.Ordinal);
        var fingerprints = new List<RecordFingerprint>(keys.Count);
        foreach (var record in records)
        {
            token.ThrowIfCancellationRequested();
            var (key, bytes) = unpack(record);
            fingerprints.Add(protection.Fingerprint(key, bytes));
            pending.Remove(key);
        }
        foreach (var key in pending) fingerprints.Add(protection.Fingerprint(key, null));
        await protection.VerifyManyAsync(fingerprints, token).ConfigureAwait(false);
        return records;
    }

    internal async ValueTask<IRevisionEditSession<T>> BeginEditAsync(string key,
        Func<string, CancellationToken, ValueTask<IRetainedPayloadLease>> acquire,
        RetainedEditingSupport<T> editing, Func<T, CancellationToken, ValueTask<T>> save, CancellationToken token)
    {
        IRetainedPayloadLease lease;
        byte[] snapshot;
        using (await coordinator.AcquireAsync(key, token).ConfigureAwait(false))
        {
            lease = await acquire(key, token).ConfigureAwait(false);
            try
            {
                snapshot = await lease.ReadAsync(token).ConfigureAwait(false);
                var verified = await protection.VerifyAsync(key, snapshot, token).ConfigureAwait(false);
                lease = new VerifiedRetainedLease(lease, verified.PayloadDigest!);
            }
            catch { lease.Dispose(); throw; }
        }
        return editing.BeginVerified(lease, key, save, snapshot);
    }
}

/// <summary>A retained original legitimately differs from the current head after a concurrent edit.
/// Verify its in-memory fingerprint on every history read, including conflict resolution.</summary>
internal sealed class VerifiedRetainedLease(IRetainedPayloadLease inner, string digest) : IRetainedPayloadLease
{
    public Guid RecordId => inner.RecordId;
    public string Key => inner.Key;
    public void Renew(TimeSpan duration) => inner.Renew(duration);
    public IRetainedPayloadUse AcquireUse() => new VerifiedUse(inner.AcquireUse(), digest);
    public async ValueTask<byte[]> ReadAsync(CancellationToken cancellationToken = default)
        => Verify(await inner.ReadAsync(cancellationToken).ConfigureAwait(false), digest);
    public void Dispose() => inner.Dispose();

    private static byte[] Verify(byte[] snapshot, string expected)
        => RecordFingerprints.Digest(snapshot) == expected ? snapshot : throw new RecordRollbackException();

    private sealed class VerifiedUse(IRetainedPayloadUse use, string expected) : IRetainedPayloadUse
    {
        public bool IsSameIncarnation => use.IsSameIncarnation;
        public async ValueTask<byte[]> ReadAsync(CancellationToken cancellationToken = default)
            => Verify(await use.ReadAsync(cancellationToken).ConfigureAwait(false), expected);
        public void Dispose() => use.Dispose();
    }
}
