using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Repository;

namespace Idb.Libraries.Repositories;

// Internal operation boundary. The borrowed view is valid only inside the callback.
// It is never shared between callers or retained beyond the authenticated lease.
internal interface IRepositoryWriteSession<T> where T : class, IStoredContract<T>
{
    // A projecting peer can normalize editable fields or supply server-only values. A local
    // acknowledgement then needs the accepted object, not just a new delivery stamp.
    bool ReturnsCanonicalValues => false;
    bool SupportsComposition => true;
    ValueTask<TResult> ExecuteAsync<TResult>(Func<IEnvelopeMetadataRepository<T>, ValueTask<TResult>> operation,
        CancellationToken cancellationToken);
}
