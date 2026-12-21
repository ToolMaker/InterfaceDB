using Idb.Core.Revisions;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Serialization;

namespace Idb.Libraries.Implementation.Serialization;

public sealed class StrictTimestampMatchStrategy<TContract> : IWriteConflictStrategy<TContract>
    where TContract : class, IStoredContract<TContract>
{
    public ValueTask<EnvelopeWriteDecision<TContract>> DecideAsync(EnvelopeWriteConflict<TContract> context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new EnvelopeWriteDecision<TContract>(
            RevisionRules.Matches(context.IsInsert, context.CurrentRevision, context.ExpectedRevision)));
    }
}
