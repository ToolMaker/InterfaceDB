namespace InterfaceDB.Contracts;

[AttributeUsage(AttributeTargets.Interface | AttributeTargets.Class | AttributeTargets.Property | AttributeTargets.Field)]
public sealed class NotSearchIndexedAttribute : Attribute;
