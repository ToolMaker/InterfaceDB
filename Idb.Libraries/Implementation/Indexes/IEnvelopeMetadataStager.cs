using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

internal interface IEnvelopeMetadataStager<TContract>
    where TContract : class, IStoredContract<TContract>
{
    IObjectEnvelope<TContract> Stage(
        TContract detachedEntity,
        string? existingEnvelopeCacheKey,
        byte[]? extensionMetadata);
}
