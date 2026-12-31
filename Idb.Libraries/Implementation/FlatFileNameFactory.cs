using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage.Memory;

namespace InterfaceDB.Engine.Storage.Files;

public class FlatFileNameFactory<TContract> :
    FlatFileStorageIdentityFactory<TContract, Guid>
    where TContract : class, IStoredContract<TContract>
{
    public FlatFileNameFactory(IDbContractConfigDto<TContract> config)
        : base(config, new InMemoryGuidV7EnvelopeKeyFactory<TContract>())
    {
    }
}
