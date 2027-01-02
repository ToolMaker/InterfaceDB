// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Serialization;

namespace InterfaceDB.Engine.Caching;

internal interface IScalarSnapshotCache<T> where T : class, IStoredContract<T>
{
    ICommittedEnvelopeSnapshot<T> Wrap(ICommittedEnvelopeSnapshot<T> encoded, IObjectSerializer<T> serializer,
        IObjectEnvelope<T> envelope, bool fromStorage);
}

// One budget per keyed repository. The queue must never keep a deleted record,
// a retired revision or its payload alive. Reads never wait for cache admission.
internal sealed class ScalarSnapshotCache<T>(IScalarReadCopies<T> copies, int budget)
    : IScalarSnapshotCache<T>, IDisposable where T : class, IStoredContract<T>
{
    private readonly IScalarReadCopies<T> _copies = copies;
    private readonly Queue<(WeakReference<Entry> Reference, int Charge)> _admitted = new();
    private int _used;
    private bool _disposed;

    public ICommittedEnvelopeSnapshot<T> Wrap(ICommittedEnvelopeSnapshot<T> encoded, IObjectSerializer<T> serializer,
        IObjectEnvelope<T> envelope, bool fromStorage)
    {
        // Allow for UTF-16 expansion and a separate envelope. A minimum charge
        // bounds the number of queue entries even for very small payloads.
        long charge = Math.Max(512, 256 + 2L * encoded.ByteLength);
        if (charge > budget || envelope.ObjectInstance is not { } instance || !_copies.Supports(serializer, instance)) return encoded;
        var entry = new Entry(this, encoded, (int)charge);
        // Seed only from the just-decoded, validated storage row, before its
        // envelope is attached to a snapshot or the caller can edit the row.
        // A pending proposal cannot evict a committed cache entry.
        if (fromStorage && (envelope.ExtensionMetadata?.Length ?? 0) <= EnvelopeExtensionMetadataLimits.MaximumByteLength)
            entry.TryAdmit(instance, envelope);
        return entry;
    }

    private void Admit(Entry entry, T owned, int charge)
    {
        // The caller already has the committed value. If this optional fill
        // loses a race, a later read can try again without delaying this one.
        if (!Monitor.TryEnter(_admitted)) return;
        try
        {
            if (_disposed || entry.Template is not null) return;
            while (charge > budget - _used) EvictOldest();
            _admitted.Enqueue((new(entry), charge));
            _used += charge;
            entry.Template = owned;
        }
        finally { Monitor.Exit(_admitted); }
    }

    private void EvictOldest()
    {
        var (reference, charge) = _admitted.Dequeue();
        if (reference.TryGetTarget(out var entry)) entry.Template = null;
        _used -= charge;
    }

    public void Dispose()
    {
        lock (_admitted)
        {
            _disposed = true;
            while (_admitted.Count > 0) EvictOldest();
        }
    }

    // Revision ownership follows the existing immutable snapshot, never a key.
    private sealed class Entry(ScalarSnapshotCache<T> owner, ICommittedEnvelopeSnapshot<T> encoded, int charge)
        : ICommittedEnvelopeSnapshot<T>
    {
        internal volatile T? Template;
        public int ByteLength => encoded.ByteLength;

        public T Materialize(bool attachEnvelope = true)
        {
            if (!attachEnvelope) return encoded.Materialize(false);
            if (Template is { } template)
                return owner._copies.TryCopy(template) ?? encoded.Materialize();

            // Cache a separate copy of committed bytes, never the writer's
            // object or any instance that a reader can edit.
            var decoded = encoded.Materialize();
            TryAdmit(decoded);
            return decoded;
        }

        internal void TryAdmit(T decoded, IObjectEnvelope<T>? source = null)
        {
            if (owner._copies.TryCopy(decoded, source) is { } owned)
                owner.Admit(this, owned, charge);
        }
    }
}
