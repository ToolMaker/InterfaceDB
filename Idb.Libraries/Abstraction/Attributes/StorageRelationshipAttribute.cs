namespace Idb.Libraries.Abstractions.Attributes;

/// <summary>
/// Declares a read-only equality link to an independently registered local storage contract.
/// Use a target type for a scalar key, or just a key name on an embedded contract property.
/// Use AddRelationship to select specific repositories when either contract has multiple registrations.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class StorageRelationshipAttribute : Attribute
{
    /// <summary>Match the named property on the embedded contract with the same property in its store.</summary>
    public StorageRelationshipAttribute(string targetKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetKey);
        TargetKey = targetKey;
    }

    /// <summary>Match this scalar property with the named property on the target storage contract.</summary>
    public StorageRelationshipAttribute(Type targetContract, string targetKey) : this(targetKey)
    {
        ArgumentNullException.ThrowIfNull(targetContract);
        TargetContract = targetContract;
    }

    public Type? TargetContract { get; }
    public string TargetKey { get; }

    /// <summary>Unique DI and policy key. Defaults to the annotated property name.</summary>
    public string? Name { get; init; }
}
