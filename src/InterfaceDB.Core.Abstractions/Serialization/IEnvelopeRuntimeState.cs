// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Contracts;

// Optional in-memory ownership state. It is never part of an encoded envelope.
// Custom envelopes without this capability use weak-table fallback storage.
internal interface IEnvelopeRuntimeState
{
    long CommitOrder { get; set; }
}

// CopyEnvelope preserves all the writable metadata of these envelopes.
// Complex envelopes must supply an explicit snapshotter.
internal interface IScalarWriteEnvelope
{
    bool SupportsScalarWriteSnapshot { get; }
}

// An envelope may defer allocating the empty, mutable dictionary until first access.
internal interface IEncryptedFieldPresence
{
    bool HasEncryptedFieldValues { get; }
}

internal interface IEnvelopeCacheState<TContract> : IEnvelopeRuntimeState
    where TContract : class, IStoredContract<TContract>
{
    ICommittedEnvelopeSnapshot<TContract>? CommittedSnapshot { get; set; }
    TContract? CachedOwner { get; set; }

    // Set only on a published cache entry. Zero means there is no comparison hint.
    ushort PayloadChangeHint { get; set; }

    // Only a provider with atomic compare-and-clear may retire an observed weak slot.
    void RetireExpiredReference(WeakReference<TContract> observed);
}
