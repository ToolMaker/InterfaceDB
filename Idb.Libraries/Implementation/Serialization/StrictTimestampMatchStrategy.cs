// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Engine.Revisions;

public sealed class StrictTimestampMatchStrategy<TContract> : IWriteConflictStrategy<TContract>
    where TContract : class, IStoredContract<TContract>
{
    public bool ComparesRevisionsOnly => true;

    public ValueTask<EnvelopeWriteDecision<TContract>> DecideAsync(EnvelopeWriteConflict<TContract> context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new EnvelopeWriteDecision<TContract>(
            RevisionRules.Matches(context.IsInsert, context.CurrentRevision, context.ExpectedRevision, cancellationToken)));
}
