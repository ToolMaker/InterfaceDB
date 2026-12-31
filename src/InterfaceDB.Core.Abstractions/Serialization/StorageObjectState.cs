namespace InterfaceDB.Contracts;

/// <summary>
/// Describes whether an envelope still represents an active persisted object.
/// </summary>
public enum StorageObjectState
{
    Active = 0,
    Deleted = 1
}
