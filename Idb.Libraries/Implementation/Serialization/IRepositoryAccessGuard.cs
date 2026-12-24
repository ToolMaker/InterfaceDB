namespace Idb.Libraries.Implementation.Serialization;

/// <summary>Check provider availability before an index-only answer or a reentrant writer lock.</summary>
internal interface IRepositoryAccessGuard
{
    // A provider may certify indexed candidates only while its committed snapshot is usable.
    // Permission checks still apply to every operation, including zero-result queries.
    bool CanReuseIndexedCandidates => false;
    void BeforeIndexedRead();
    void BeforeMutation();
}
