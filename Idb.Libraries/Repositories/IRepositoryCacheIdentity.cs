namespace InterfaceDB.Repositories.Synchronization;

/// <summary>
/// Supplies an account/dataset identity for cache isolation. A remote implementation may need initial
/// server approval; persist that approval or supply trusted server configuration for offline startup.
/// This is an identity guard, not an authorization decision; applications still enforce offline access policy.
/// </summary>
public interface IRepositoryCacheIdentity
{
    ValueTask<string> GetCacheIdentityAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Identifies the approved account and dataset independently of contract version and serializer.
/// Implementations must enforce the stored interface's access declaration and recheck the active
/// account. Return the same opaque value across upgrades, never across accounts or data scopes.
/// </summary>
public interface IRepositoryCachePartition : IRepositoryCacheIdentity
{
    ValueTask<string> GetCachePartitionAsync(CancellationToken cancellationToken = default);
}
