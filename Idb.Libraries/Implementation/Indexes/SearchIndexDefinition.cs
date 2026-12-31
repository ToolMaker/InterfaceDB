using InterfaceDB.Contracts;

namespace InterfaceDB.Engine.Indexes;

internal sealed record SearchIndexDefinition(
    string Path,
    Type ValueType,
    SearchIndexMode Mode,
    Func<object, object?> Getter);
