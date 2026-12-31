namespace InterfaceDB.Engine.Storage.Files;

/// <summary>Checks the runtime setting and actual exclusive-open behavior. This does not
/// qualify cross-host network filesystems or replace device durability testing.</summary>
public sealed class PlatformFileLeaseValidation : IFileLeaseValidation
{
    public static PlatformFileLeaseValidation Instance { get; } = new();

    internal static void RequireLockingEnabled() => FileLeaseValidation.RequireLockingEnabled();

    public void RequireExclusiveHandles(string directory) => FileLeaseValidation.RequireExclusiveHandles(directory);
}
