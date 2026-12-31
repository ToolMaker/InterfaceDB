namespace InterfaceDB.Repositories.Resilient;

internal sealed record ResilientEnvelopeMetadata(
    byte FormatVersion,
    long RevisionTimestampUtcMicroseconds,
    bool IsTombstone,
    Guid PendingMutationId,
    PendingMutationKind PendingMutationKind,
    Guid LastAppliedMutationId,
    long BasePeerRevision = -1,
    string? CacheScope = null,
    string? RemoteIdentity = null,
    string? RemoteStorageKey = null)
{
    internal const byte CurrentFormatVersion = 3;

    internal static ResilientEnvelopeMetadata Empty { get; } = new(
        CurrentFormatVersion,
        RevisionTimestampUtcMicroseconds: 0,
        IsTombstone: false,
        PendingMutationId: Guid.Empty,
        PendingMutationKind.None,
        LastAppliedMutationId: Guid.Empty);

    internal bool HasPendingMutation => PendingMutationId != Guid.Empty;

    internal bool BelongsToCache(string? scope, string? identity) =>
        FormatVersion == CurrentFormatVersion && BasePeerRevision >= 0
        && CacheScope == scope && RemoteIdentity == identity;
}
