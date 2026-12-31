using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes
{
    public interface IEnvelopeLifecycle<TContract> where TContract : class, IStoredContract<TContract>
    {
        ValueTask<IObjectEnvelope<TContract>> WrapAsync(
        TContract entity
        //Func<TContract, ValueTask<IObjectEnvelope<TContractType>>> action
            );

        TContract Unwrap(IObjectEnvelope<TContract> envelope);
    }
}
