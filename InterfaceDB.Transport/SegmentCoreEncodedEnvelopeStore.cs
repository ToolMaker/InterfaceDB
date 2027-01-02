// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;
using InterfaceDB.Engine.Storage.SegmentCore.Sessions;
using InterfaceDB.Engine.Storage.Transactions;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Search;

namespace InterfaceDB.Networking.Tcp;

/// <summary>
/// Owns a SegmentCore store of opaque values. A committed view keeps keys,
/// bytes and change history together across pages while writes continue.
/// </summary>
public sealed class SegmentCoreEncodedEnvelopeStore : IEncodedEnvelopeStore, IEncodedStoreLimits, ICommittedReadSource, IPartitionIndexDiagnostics, IGenerationStore, IExactBatchJournal, ICurrentChangeBatchReader, InterfaceDB.Engine.Storage.IStorageCommitDiagnostics, Engine.Storage.IStorageCommitBarrier, IChangeJournalDiagnostics
{
    public ValueTask FlushCommitsAsync(CancellationToken cancellationToken = default)
        => _inner.FlushCommitsAsync(cancellationToken);

    public ChangeJournalSelection JournalSelection => _inner.JournalSelection;
    public InterfaceDB.Engine.Storage.StorageCommitInfo? CommitInfo => _inner.CommitInfo;

    bool IExactBatchJournal.SupportsCommitCursors => true;
    bool ICurrentChangeBatchReader.SupportsCurrentChangeBatches => true;

    private readonly JournaledEncodedEnvelopeStore<SegmentCoreRecord, SegmentCoreCheckpointResult> _inner;

    private SegmentCoreEncodedEnvelopeStore(JournaledEncodedEnvelopeStore<SegmentCoreRecord, SegmentCoreCheckpointResult> inner)
        => _inner = inner;

    public TransportLimits Limits => _inner.Limits;
    public EncodedStoreCapabilities Capabilities => _inner.Capabilities;
    public PartitionIndexStatistics PartitionIndexStatistics => _inner.PartitionIndexStatistics;
    public int RetainedChangeCount => _inner.RetainedChangeCount;

    public ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken cancellationToken = default)
        => _inner.ExecuteAsync(request, cancellationToken);
    public IEncodedEnvelopeStore? TryOpenCommittedRead() => _inner.TryOpenCommittedRead();
    public ValueTask DisposeAsync() => _inner.DisposeAsync();
    IReadOnlySet<string> IGenerationStore.GetChangePartitions() => _inner.GetChangePartitions();

    internal static ValueTask<byte[]?> ReadJournalBytesAsync(IRecordReader store, string key, byte[]? candidate, CancellationToken token)
        => JournaledEncodedEnvelopeStore<SegmentCoreRecord, SegmentCoreCheckpointResult>.ReadJournalBytesAsync(store, key, candidate, token);
    internal static ValueTask StageJournalAsync(IAtomicRecordBatch batch, string key, byte[] snapshot, CancellationToken token)
        => JournaledEncodedEnvelopeStore<SegmentCoreRecord, SegmentCoreCheckpointResult>.StageJournalAsync(batch, key, snapshot, token);

    /// <summary>Choose the durable transaction protocol when creating a store. The selected
    /// protocol is part of the on-disk identity and must match on every subsequent open.
    /// Uses <see cref="ChangeJournalLayout.Automatic"/> for change feeds.</summary>
    public static ValueTask<SegmentCoreEncodedEnvelopeStore> OpenAsync(
        string path, TransportLimits? limits = null, int maximumEnumerationKeys = 100_000,
        CancellationToken cancellationToken = default, int retainedChangeCount = 2048,
        int? maximumPartitionKeys = null, InterfaceDB.Engine.Diagnostics.IDatabaseTelemetry? telemetry = null,
        IPartitionKeyIndexFactory? keyIndexFactory = null,
        SegmentCoreTransactionProtocol transactionProtocol = SegmentCoreTransactionProtocol.ParticipantCommit)
        => OpenSessionAsync(SegmentCoreSessionFactory.Instance, path, limits, maximumEnumerationKeys,
            cancellationToken, retainedChangeCount, maximumPartitionKeys, telemetry, keyIndexFactory, transactionProtocol);

    /// <summary>Choose a retention layout for change feeds. See <see cref="ChangeJournalLayout"/>
    /// before switching a store that needs to remain readable by older servers.</summary>
    public static ValueTask<SegmentCoreEncodedEnvelopeStore> OpenWithJournalLayoutAsync(
        string path, ChangeJournalLayout layout, TransportLimits? limits = null, int maximumEnumerationKeys = 100_000,
        CancellationToken cancellationToken = default, int retainedChangeCount = 2048,
        int? maximumPartitionKeys = null, InterfaceDB.Engine.Diagnostics.IDatabaseTelemetry? telemetry = null,
        IPartitionKeyIndexFactory? keyIndexFactory = null,
        SegmentCoreTransactionProtocol transactionProtocol = SegmentCoreTransactionProtocol.ParticipantCommit)
        => OpenSessionAsync(SegmentCoreSessionFactory.Instance, path, limits, maximumEnumerationKeys,
            cancellationToken, retainedChangeCount, maximumPartitionKeys, telemetry, keyIndexFactory, transactionProtocol, layout);

    /// <summary>Server configuration for the commit policy. The transport keeps ownership of durability,
    /// history and capacity checks. A supplied file system is borrowed for the lifetime of the session.</summary>
    public static ValueTask<SegmentCoreEncodedEnvelopeStore> OpenWithCommitMethodAsync(
        string path, Engine.Storage.CommitMethod commitMethod,
        ChangeJournalLayout layout = ChangeJournalLayout.Automatic, TransportLimits? limits = null,
        int maximumEnumerationKeys = 100_000, CancellationToken cancellationToken = default, int retainedChangeCount = 2048,
        int? maximumPartitionKeys = null, Engine.Diagnostics.IDatabaseTelemetry? telemetry = null,
        IPartitionKeyIndexFactory? keyIndexFactory = null,
        SegmentCoreTransactionProtocol transactionProtocol = SegmentCoreTransactionProtocol.ParticipantCommit,
        Engine.Storage.Files.Contracts.IDurableFileSystem? files = null)
        => OpenSessionAsync(SegmentCoreSessionFactory.Instance, path, limits, maximumEnumerationKeys, cancellationToken,
            retainedChangeCount, maximumPartitionKeys, telemetry, keyIndexFactory, transactionProtocol, layout, commitMethod, files);

    /// <summary>Select physical writes independently of when a commit can be acknowledged.
    /// AfterWrite also requires explicit client opt-in. All other settings retain the durable contract.</summary>
    public static ValueTask<SegmentCoreEncodedEnvelopeStore> OpenWithWriteOptionsAsync(
        string path, Engine.Storage.StorageWriteOptions writes,
        Engine.Storage.CommitMethod commitMethod = Engine.Storage.CommitMethod.Conservative,
        ChangeJournalLayout layout = ChangeJournalLayout.Automatic, TransportLimits? limits = null,
        int maximumEnumerationKeys = 100_000, CancellationToken cancellationToken = default, int retainedChangeCount = 2048,
        int? maximumPartitionKeys = null, Engine.Diagnostics.IDatabaseTelemetry? telemetry = null,
        IPartitionKeyIndexFactory? keyIndexFactory = null,
        SegmentCoreTransactionProtocol transactionProtocol = SegmentCoreTransactionProtocol.ParticipantCommit,
        Engine.Storage.Files.Contracts.IDurableFileSystem? files = null)
        => OpenSessionAsync(SegmentCoreSessionFactory.Instance, path, limits, maximumEnumerationKeys, cancellationToken,
            retainedChangeCount, maximumPartitionKeys, telemetry, keyIndexFactory, transactionProtocol, layout, commitMethod, files, writes);

    internal static async ValueTask<SegmentCoreEncodedEnvelopeStore> OpenSessionAsync(
        IStorageSessionFactory<SegmentCoreOptions, IWindowedJournalSession> factory,
        string path, TransportLimits? limits, int maximumEnumerationKeys, CancellationToken cancellationToken,
        int retainedChangeCount, int? maximumPartitionKeys, InterfaceDB.Engine.Diagnostics.IDatabaseTelemetry? telemetry,
        IPartitionKeyIndexFactory? keyIndexFactory,
        SegmentCoreTransactionProtocol transactionProtocol = SegmentCoreTransactionProtocol.ParticipantCommit,
        ChangeJournalLayout layout = ChangeJournalLayout.Automatic,
        Engine.Storage.CommitMethod commitMethod = Engine.Storage.CommitMethod.Conservative,
        Engine.Storage.Files.Contracts.IDurableFileSystem? files = null,
        Engine.Storage.StorageWriteOptions writes = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        writes.Validate();
        var options = CreateOptions(transactionProtocol, telemetry) with
        {
            Writes = writes,
            CommitMethod = commitMethod,
            DurableFileSystem = files is null ? PlatformDurableFileSystem.Instance
                : files as Engine.Storage.SegmentCore.ObjectLog.IDurableFileSystem ?? new PlatformDurableFileSystem(files)
        };
        return new(await JournaledEncodedEnvelopeStore<SegmentCoreRecord, SegmentCoreCheckpointResult>
            .OpenWithJournalLayoutAsync(factory, path, options, layout, limits, maximumEnumerationKeys, cancellationToken,
                retainedChangeCount, maximumPartitionKeys, keyIndexFactory).ConfigureAwait(false));
    }

    internal static SegmentCoreOptions CreateOptions(SegmentCoreTransactionProtocol transactionProtocol,
        InterfaceDB.Engine.Diagnostics.IDatabaseTelemetry? telemetry)
    {
        if (!Enum.IsDefined(transactionProtocol)) throw new ArgumentOutOfRangeException(nameof(transactionProtocol));
        return new SegmentCoreOptions
        {
            Telemetry = telemetry,
            TransactionProtocol = transactionProtocol,
            LogOptions = new StripedObjectLogProbeOptions
            {
                // The server requires a separate barrier at the authority for either protocol.
                DurabilityStrategy = ObjectLogDurabilityStrategy.ExplicitFlush
            }
        };
    }
}
