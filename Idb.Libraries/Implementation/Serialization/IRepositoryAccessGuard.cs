namespace Idb.Libraries.Implementation.Serialization;

/// <summary>Check provider availability before an index-only answer or a reentrant writer lock.</summary>
internal interface IRepositoryAccessGuard
{
    void BeforeIndexedRead();
    void BeforeMutation();
}
