using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Serialization;

namespace Idb.Libraries.Abstractions.Services;

// Internal only. A staged envelope contains detached plaintext and must be sealed
// before it is exposed to a serializer, revision policy or cache.
internal interface IStagedEnvelopeLifecycle<T> where T : class, IStoredContract<T>
{
    IObjectEnvelope<T> Stage(T entity);
    void Seal(IObjectEnvelope<T> envelope);
}
