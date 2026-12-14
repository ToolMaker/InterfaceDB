using Idb.Libraries.Abstractions.Options;
using Microsoft.Extensions.DependencyInjection;

namespace Idb.Libraries.Implementation.Encryption;

/// <summary>Prevent a DI override or a duplicate registration from silently changing the trust boundary.</summary>
internal static class RollbackPolicyRegistration
{
    internal static StoragePolicy Select(StoragePolicy? declared, StoragePolicy? supplied)
    {
        var effective = supplied ?? declared ?? StoragePolicy.Default;
        if (declared?.RollbackAnchor is not null) RequireSameAnchor(declared, effective);
        return effective;
    }

    internal static void Validate(IServiceCollection services, string key, StoragePolicy requested)
    {
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(StoragePolicy) && descriptor.IsKeyedService &&
                Equals(descriptor.ServiceKey, key) && descriptor.KeyedImplementationInstance is StoragePolicy registered)
                RequireSameAnchor(requested, registered);
        }
    }

    internal static StoragePolicy Resolve(IServiceProvider provider, object? key, StoragePolicy expected)
    {
        var policy = provider.GetRequiredKeyedService<StoragePolicy>(key);
        RequireSameAnchor(expected, policy);
        return policy;
    }

    private static void RequireSameAnchor(StoragePolicy expected, StoragePolicy actual)
    {
        if (!ReferenceEquals(expected.RollbackAnchor, actual.RollbackAnchor))
            throw new InvalidOperationException(
                "Conflicting rollback policies. Keep the same independent anchor for the contract and its registered storage policy.");
    }
}
