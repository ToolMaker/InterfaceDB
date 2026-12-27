using Idb.Storage.Abstractions.Records;
using Idb.Storage.SegmentCore.Sessions;
using Idb.Storage.SegmentCore;
using Idb.Storage.SegmentCore.ObjectLog;

namespace Idb.Transport;

/// <summary>
/// Owns a durable SegmentCore store of opaque values. All access is serialized through this
/// adapter. Enumeration is ordinal keyset pagination of current state, not a durable snapshot.
/// </summary>
public sealed class SegmentCoreEncodedEnvelopeStore : IEncodedEnvelopeStore, IPartitionIndexDiagnostics, IGenerationStore, IExactBatchJournal, ICurrentChangeBatchReader
{
    bool IExactBatchJournal.SupportsCommitCursors => true;
    bool ICurrentChangeBatchReader.SupportsCurrentChangeBatches => true;

    private readonly JournaledEncodedEnvelopeStore<SegmentCoreRecord, SegmentCoreCheckpointResult> _inner;

    private SegmentCoreEncodedEnvelopeStore(JournaledEncodedEnvelopeStore<SegmentCoreRecord, SegmentCoreCheckpointResult> inner)
        => _inner = inner;

    public EncodedStoreCapabilities Capabilities => _inner.Capabilities;
    public PartitionIndexStatistics PartitionIndexStatistics => _inner.PartitionIndexStatistics;
    public int RetainedChangeCount => _inner.RetainedChangeCount;

    public ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken cancellationToken = default)
        => _inner.ExecuteAsync(request, cancellationToken);
    public ValueTask DisposeAsync() => _inner.DisposeAsync();
    IReadOnlySet<string> IGenerationStore.GetChangePartitions() => _inner.GetChangePartitions();

    internal static ValueTask<byte[]?> ReadJournalBytesAsync(IRecordReader store, string key, byte[]? candidate, CancellationToken token)
        => JournaledEncodedEnvelopeStore<SegmentCoreRecord, SegmentCoreCheckpointResult>.ReadJournalBytesAsync(store, key, candidate, token);
    internal static ValueTask StageJournalAsync(IAtomicRecordBatch batch, string key, byte[] snapshot, CancellationToken token)
        => JournaledEncodedEnvelopeStore<SegmentCoreRecord, SegmentCoreCheckpointResult>.StageJournalAsync(batch, key, snapshot, token);

    /// <summary>Choose the durable transaction protocol when creating a store. The selected
    /// protocol is part of the on-disk identity and must match on every subsequent open.</summary>
    public static ValueTask<SegmentCoreEncodedEnvelopeStore> OpenAsync(
        string path, TransportLimits? limits = null, int maximumEnumerationKeys = 100_000,
        CancellationToken cancellationToken = default, int retainedChangeCount = 2048,
        int? maximumPartitionKeys = null, Idb.Diagnostics.IDatabaseTelemetry? telemetry = null,
        IPartitionKeyIndexFactory? keyIndexFactory = null,
        SegmentCoreTransactionProtocol transactionProtocol = SegmentCoreTransactionProtocol.ParticipantCommit)
        => OpenSessionAsync(SegmentCoreSessionFactory.Instance, path, limits, maximumEnumerationKeys,
            cancellationToken, retainedChangeCount, maximumPartitionKeys, telemetry, keyIndexFactory, transactionProtocol);

    internal static async ValueTask<SegmentCoreEncodedEnvelopeStore> OpenSessionAsync(
        IStorageSessionFactory<SegmentCoreOptions, IWindowedJournalSession> factory,
        string path, TransportLimits? limits, int maximumEnumerationKeys, CancellationToken cancellationToken,
        int retainedChangeCount, int? maximumPartitionKeys, Idb.Diagnostics.IDatabaseTelemetry? telemetry,
        IPartitionKeyIndexFactory? keyIndexFactory,
        SegmentCoreTransactionProtocol transactionProtocol = SegmentCoreTransactionProtocol.ParticipantCommit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Enum.IsDefined(transactionProtocol)) throw new ArgumentOutOfRangeException(nameof(transactionProtocol));
        var options = new SegmentCoreOptions
        {
            Telemetry = telemetry,
            TransactionProtocol = transactionProtocol,
            LogOptions = new StripedObjectLogProbeOptions
            {
                // With a mutation WAL the complete transaction (including history and
                // clock) is flushed before publication. Derived stripes are flushed
                // before checkpointing. Never expose a relaxed durability override.
                DurabilityStrategy = transactionProtocol == SegmentCoreTransactionProtocol.MutationWriteAheadLog
                    ? ObjectLogDurabilityStrategy.ExplicitFlush : ObjectLogDurabilityStrategy.WriteThrough
            }
        };
        return new(await JournaledEncodedEnvelopeStore<SegmentCoreRecord, SegmentCoreCheckpointResult>
            .OpenAsync(factory, path, options, limits, maximumEnumerationKeys, cancellationToken,
                retainedChangeCount, maximumPartitionKeys, keyIndexFactory).ConfigureAwait(false));
    }
}
