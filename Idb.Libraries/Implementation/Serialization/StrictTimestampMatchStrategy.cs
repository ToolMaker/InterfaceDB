using InterfaceDB.Contracts;

namespace InterfaceDB.Engine.Revisions;

public sealed class StrictTimestampMatchStrategy<TContract> : IWriteConflictStrategy<TContract>
    where TContract : class, IStoredContract<TContract>
{
    public ValueTask<EnvelopeWriteDecision<TContract>> DecideAsync(EnvelopeWriteConflict<TContract> context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new EnvelopeWriteDecision<TContract>(
            Matches(context.IsInsert, context.CurrentRevision, context.ExpectedRevision, cancellationToken)));

    internal static bool Matches(bool isInsert, long? current, long expected, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return RevisionRules.Matches(isInsert, current, expected);
    }
}
