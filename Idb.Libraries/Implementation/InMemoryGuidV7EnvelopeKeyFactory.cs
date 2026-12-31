using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Envelopes;

namespace InterfaceDB.Engine.Storage.Memory;

public sealed class InMemoryGuidV7EnvelopeKeyFactory<TContract> : IEnvelopeKeyFactory<TContract, Guid>
    where TContract : class, IStoredContract<TContract>
{
    public Guid CreateKey(TContract instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        return Guid.CreateVersion7();
    }
}
