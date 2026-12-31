using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Resilient;

/// <summary>
/// Supplies domain-owned identity and value-copy behavior without observing storage envelopes.
/// </summary>
public interface IResilientEntityMapper<TContract>
    where TContract : class, IStoredContract<TContract>
{
    /// <summary>
    /// Returns the stable logical lookup key shared by the preferred and peer repositories. It
    /// must identify exactly one logical entity in each endpoint. Provider-owned physical
    /// envelope-cache keys may differ and are deliberately not supplied by this mapper.
    /// </summary>
    string GetStorageKey(TContract entity);

    /// <summary>
    /// Creates a value copy that has no storage envelope. The copy must not share mutable
    /// collections or mutable child objects with <paramref name="source"/>; immutable subgraphs
    /// may be shared. The coordinator uses this when it needs an independent value.
    /// An isolated local read can instead pass directly to the caller with a logical envelope.
    /// </summary>
    TContract CreateDetachedCopy(TContract source);

    /// <summary>
    /// Copies persisted domain values without reading, replacing, or attaching an envelope.
    /// Mutable collections and child objects must also be copied so later changes to either
    /// instance cannot mutate the other endpoint or an application result implicitly.
    /// </summary>
    void CopyValues(TContract source, TContract target);
}
