using Idb.Core.Abstractions.Indexes;
using Idb.Core.Indexes;
using Idb.Storage.Abstractions.Memory;
using Idb.Storage.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Idb.Libraries.Implementation.Indexes;

// Only the factories are shared. The contract, each runtime type, a supplemental
// relationship and each authorized server partition own independent repositories.
internal sealed record SearchIndexServices(IPropertyIndexFactory Properties, IIndexRepositoryFactory Repositories)
{
    internal static SearchIndexServices Default { get; } =
        new(ManagedPropertyIndexFactory.Instance, ResidentStoreFactory.Instance);
}

internal static class CoreRegistration
{
    internal static void AddCoreDefaults(this IServiceCollection services)
    {
        services.TryAddSingleton(SearchIndexServices.Default.Properties);
        services.TryAddSingleton(SearchIndexServices.Default.Repositories);
    }

    internal static SearchIndexServices IndexFactory(this IServiceProvider services, object? databaseKey)
        => new(services.GetKeyedService<IPropertyIndexFactory>(databaseKey)
                ?? services.GetRequiredService<IPropertyIndexFactory>(),
            services.GetKeyedService<IIndexRepositoryFactory>(databaseKey)
                ?? services.GetRequiredService<IIndexRepositoryFactory>());
}
