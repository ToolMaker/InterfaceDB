using Idb.Core.Abstractions.Indexes;
namespace Idb.Core.Indexes;

public sealed class ManagedPropertyIndexFactory : IPropertyIndexFactory
{
    public static ManagedPropertyIndexFactory Instance { get; } = new();

    public IPropertyIndex Create(Type valueType, IndexFeatures features)
    {
        ArgumentNullException.ThrowIfNull(valueType);
        if ((features & ~IndexFeatures.All) != 0)
            throw new ArgumentOutOfRangeException(nameof(features));
        return new PropertySearchIndex(valueType, features);
    }
}
