// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Contracts;

/// <summary>Optional infrastructure capability: uncached committed payload capture. The caller
/// must coordinate repository-owned mutations; this is not a cross-process snapshot transaction.</summary>
public interface ICommittedEnvelopeSnapshotSource<TContract> where TContract : class, IStoredContract<TContract>
{
    ValueTask<ICommittedEnvelopeSnapshot<TContract>?> CaptureCommittedAsync(
        IObjectEnvelope<TContract> identity, int maximumBytes, CancellationToken cancellationToken = default);
}

/// <summary>Immutable encoded committed state; every materialization must be independent of
/// cached storage objects and all other materializations.</summary>
public interface ICommittedEnvelopeSnapshot<TContract> where TContract : class, IStoredContract<TContract>
{
    int ByteLength { get; }
    TContract Materialize(bool attachEnvelope = true);
}
