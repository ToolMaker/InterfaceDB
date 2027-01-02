// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Atlas.Sessions;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Repositories.Adapters.Embedded;

namespace InterfaceDB.Engine.Storage.Atlas;

/// <summary>
/// Opens an exclusive Atlas session for a journaled encoded store. Supply a dedicated
/// transport directory, distinct from any local typed or managed repository.
/// </summary>
public sealed class AtlasCoreJournalFactory(ISegmentWindowReader? windowReader = null)
    : IStorageSessionFactory<AtlasCoreOptions, IDurableWindowedJournal<AtlasCoreRecord, AtlasCoreCheckpointResult>>
{
    public async ValueTask<IDurableWindowedJournal<AtlasCoreRecord, AtlasCoreCheckpointResult>> OpenAsync(
        string directory, AtlasCoreOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var store = await AtlasCoreStore.OpenAsync(directory, options, cancellationToken).ConfigureAwait(false);
        var session = new AtlasCoreSession(store, options.MaximumTransactionLogRecordBytes, windowReader);
        return await WindowedJournal<AtlasCoreRecord, AtlasCoreCheckpointResult>.OpenAsync(session, cancellationToken,
            new(int.MaxValue, options.MaximumTransactionMutations, options.MaximumTransactionLogRecordBytes, 1024 * 1024))
            .ConfigureAwait(false);
    }
}
