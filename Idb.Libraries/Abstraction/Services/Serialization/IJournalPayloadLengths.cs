namespace InterfaceDB.Engine.Storage.Records;

/// <summary>Optional size lookup for an exclusive journal owner. The caller must
/// prevent mutations between inventory, planning and reading. Returning false
/// requests the ordinary verified read. Sizes never replace payload verification.</summary>
internal interface IJournalPayloadLengths
{
    bool TryGetPayloadLength(string key, out int bytes);
}
