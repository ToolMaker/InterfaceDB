namespace InterfaceDB.Engine.Storage.Atlas;
public sealed partial class AtlasCoreStore
{
    private string MaintenanceGroupDirectoryName(int group) => _placement.GroupDirectoryName(group);
}
