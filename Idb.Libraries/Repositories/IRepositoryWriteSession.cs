using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Repository;

namespace Idb.Libraries.Repositories;

// Internal operation boundary. The borrowed view is valid only inside the callback.
// It is never shared between callers or retained beyond the authenticated lease.
internal interface IRepositoryWriteSession<T> where T : class, IStoredContract<T>
{
    ValueTask<TResult> ExecuteAsync<TResult>(Func<IEnvelopeMetadataRepository<T>, ValueTask<TResult>> operation,
        CancellationToken cancellationToken);
}
