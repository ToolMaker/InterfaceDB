using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

public interface IEnvelopeDeleteWriter<TContract> where TContract : class, IStoredContract<TContract>
{
    ValueTask<bool> DeleteAsync(TContract entity, CancellationToken cancellationToken = default);
}
