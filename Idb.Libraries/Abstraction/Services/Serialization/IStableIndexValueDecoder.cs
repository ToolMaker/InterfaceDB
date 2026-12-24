namespace Idb.Libraries.Abstractions.Services.Serialization;

/// <summary>
/// An unchanged stored envelope decodes to the same searchable scalar values
/// across reads, for every authorized reader of the same partition. Opt in only
/// for deterministic, thread-safe decoders without read side effects or any
/// caller-dependent transformation. This permits retaining the plain indexed
/// scalar values in memory across repository sessions.
/// </summary>
public interface IStableIndexValueDecoder
{
    bool SupportsRetainedIndexValues { get; }
}
