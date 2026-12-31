namespace InterfaceDB.Contracts;

// Optional in-memory ownership state. It is never part of an encoded envelope.
// Custom envelopes without this capability use weak-table fallback storage.
internal interface IEnvelopeRuntimeState
{
    long CommitOrder { get; set; }
}

// An envelope may defer allocating the empty, mutable dictionary until first access.
internal interface IEncryptedFieldPresence
{
    bool HasEncryptedFieldValues { get; }
}

internal interface IEnvelopeCacheState<TContract> : IEnvelopeRuntimeState
    where TContract : class, IStoredContract<TContract>
{
    ICommittedEnvelopeSnapshot<TContract>? CommittedSnapshot { get; set; }
    TContract? CachedOwner { get; set; }

    // Set only on a published cache entry. Zero means there is no comparison hint.
    ushort PayloadChangeHint { get; set; }

    // Only a provider with atomic compare-and-clear may retire an observed weak slot.
    void RetireExpiredReference(WeakReference<TContract> observed);
}
