// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Relationships;

namespace InterfaceDB.Repositories.Resilient;

public sealed partial class ResilientRepository<TContract> : IRelationshipSnapshotSource<TContract>
    where TContract : class, IStoredContract<TContract>
{
    async ValueTask<string> IRelationshipSnapshotSource<TContract>.GetRelationshipIdentityAsync(CancellationToken token)
    {
        if (CompositionOptions is null || _peer is not IRelationshipSnapshotSource<TContract>)
            throw new NotSupportedException("Linked snapshots require an explicitly scoped composition with a supported remote peer.");
        await _compositionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await ValidateCompositionAccessAsync(token).ConfigureAwait(false);
            return _compositionIdentity ?? throw new UnauthorizedAccessException("The composition has no approved remote identity.");
        }
        finally { _compositionGate.Release(); }
    }
}
