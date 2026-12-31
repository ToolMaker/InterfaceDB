using System.Reflection;
using InterfaceDB.Contracts;

namespace InterfaceDB.Engine.Indexes;

internal sealed record SearchIndexDefinition(
    string Path,
    Type ValueType,
    SearchIndexMode Mode,
    Func<object, object?> Getter)
{
    // Only declared scalar indexes authorize filters. Synthetic join indexes do not.
    internal IReadOnlyList<MemberInfo> Accessors { get; init; } = [];
}
