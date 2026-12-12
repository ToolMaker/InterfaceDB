namespace Idb.Libraries.Abstractions.Services.Serialization;

/// <summary>
/// Optional capability for serializers whose independent record reads may run concurrently.
/// The decoder, model, callbacks and returned objects must be safe across simultaneous calls.
/// A decoder that performs write-back or depends on read order must not opt in.
/// </summary>
public interface IParallelEnvelopeDecoder
{
    bool SupportsParallelReads { get; }
}
