using Idb.Core.Abstractions.Indexes;
using Idb.Core.Indexes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Idb.Libraries.Implementation.Indexes;

internal static class CoreRegistration
{
    internal static void AddCoreDefaults(this IServiceCollection services)
        => services.TryAddSingleton<IPropertyIndexFactory>(ManagedPropertyIndexFactory.Instance);

    internal static IPropertyIndexFactory IndexFactory(this IServiceProvider services, object? databaseKey)
        => services.GetKeyedService<IPropertyIndexFactory>(databaseKey)
            ?? services.GetRequiredService<IPropertyIndexFactory>();
}
