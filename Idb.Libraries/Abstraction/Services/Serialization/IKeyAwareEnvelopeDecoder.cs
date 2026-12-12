using Idb.Libraries.Abstractions.Dtos;

namespace Idb.Libraries.Abstractions.Services.Serialization;

/// <summary>
/// Optional capability for plain serializers. The supplied storage key may be reused only
/// if it exactly equals the encoded key. The stored value remains authoritative on mismatch.
/// </summary>
public interface IKeyAwareEnvelopeDecoder<TContract> where TContract : class, IStoredContract<TContract>
{
    IObjectEnvelope<TContract> Deserialize(byte[] data, string expectedKey);
}
