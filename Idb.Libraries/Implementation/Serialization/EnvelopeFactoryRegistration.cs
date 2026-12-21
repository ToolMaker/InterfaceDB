using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Idb.Libraries.Implementation.Serialization;

/// <summary>Use the built-in transient factory directly so an in-flight commit can finish during
/// DI shutdown. Keep application overrides on their original keyed resolution path.</summary>
internal static class EnvelopeFactoryRegistration
{
    internal static Func<IServiceProvider, Func<IObjectEnvelope<T>>> Register<T>(
        IServiceCollection services, string key, Func<IObjectEnvelope<T>> create) where T : class, IStoredContract<T>
    {
        var standard = ServiceDescriptor.KeyedTransient<IObjectEnvelope<T>>(key, (_, _) => create());
        services.TryAdd(standard);
        return sp => ReferenceEquals(services.LastOrDefault(d => d.IsKeyedService &&
                d.ServiceType == typeof(IObjectEnvelope<T>) && Equals(d.ServiceKey, key)), standard)
            ? create
            : () => sp.GetRequiredKeyedService<IObjectEnvelope<T>>(key);
    }
}
