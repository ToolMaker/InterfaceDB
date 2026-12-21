namespace Idb.Libraries.Abstractions.Services.Serialization;

/// <summary>Optional local writer capability. Returns a lower bound for the next newly generated
/// revision, including previously deleted records. Read only after initialization and under
/// exclusive ownership. No write, reservation or record enumeration is performed.</summary>
public interface IRevisionFloor
{
    long ReadRevisionFloor();
}
