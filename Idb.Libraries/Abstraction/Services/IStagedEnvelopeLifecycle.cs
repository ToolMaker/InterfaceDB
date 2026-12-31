using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

// Internal only. A staged envelope contains detached plaintext and must be sealed
// before it is exposed to a serializer, revision policy or cache.
internal interface IStagedEnvelopeLifecycle<T> where T : class, IStoredContract<T>
{
    IObjectEnvelope<T> Stage(T entity);
    void Seal(IObjectEnvelope<T> envelope);
}
