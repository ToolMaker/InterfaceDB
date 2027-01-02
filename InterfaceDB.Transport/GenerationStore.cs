// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Networking.Tcp;

// Trusted host generation work needs the complete change partition inventory.
// Never expose this operation through the authenticated request protocol.
internal interface IGenerationStore : IEncodedEnvelopeStore
{
    IReadOnlySet<string> GetChangePartitions();
}

internal interface IGenerationStoreFactory
{
    ValueTask<IGenerationStore> OpenAsync(string directory, CancellationToken token);
}

internal sealed class SegmentCoreGenerationStoreFactory(
    TransportLimits? limits, int maximumKeys, int? maximumPartitionKeys, IDatabaseTelemetry? telemetry,
    IPartitionKeyIndexFactory? keyIndexFactory, SegmentCoreTransactionProtocol transactionProtocol) : IGenerationStoreFactory
{
    public async ValueTask<IGenerationStore> OpenAsync(string directory, CancellationToken token)
        // A new generation can belong to an existing deployment. A schema migration
        // alone must not opt it into a different history format.
        => await SegmentCoreEncodedEnvelopeStore.OpenWithJournalLayoutAsync(
            directory, ChangeJournalLayout.Preserve, limits, maximumKeys, token,
            maximumPartitionKeys: maximumPartitionKeys, telemetry: telemetry, keyIndexFactory: keyIndexFactory,
            transactionProtocol: transactionProtocol)
            .ConfigureAwait(false);
}
