using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Repositories;

public static class TitanRepositoryExtensions
{
    /// <summary>
    /// Select an admission policy. File format, cache, transaction size, batching,
    /// durability, and every caller-supplied storage bound remain unchanged.
    /// </summary>
    public static BlockStoreOptions ForEdition(this BlockStoreOptions options, TitanEdition edition)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(edition)) throw new ArgumentOutOfRangeException(nameof(edition));
        var result = options.Edition == edition ? options : options with { Edition = edition };
        result.Validate();
        return result;
    }

    /// <summary>
    /// Registers a Titan repository under its existing database key. The default is
    /// identical to AddBlockRepository. Community targets half-time admission during sustained use.
    /// </summary>
    public static IServiceCollection AddTitanRepository<T>(this IServiceCollection services,
        IDbContractConfigDto<T> contractConfig, TitanEdition edition = TitanEdition.Full,
        BlockStoreOptions? options = null, StoragePolicy? storagePolicy = null,
        IEnvelopeStorageIdentityFactory<T>? storageIdentityFactory = null, IEncryptor? encryptor = null,
        StoredRuntimeTypeAllowlist<T>? runtimeTypeAllowlist = null)
        where T : class, IStoredContract<T>
        => services.AddBlockRepository(contractConfig, (options ?? new()).ForEdition(edition),
            storagePolicy, storageIdentityFactory, encryptor, runtimeTypeAllowlist);
}
