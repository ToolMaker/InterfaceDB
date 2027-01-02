// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Maintenance;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Reporting;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Repositories.Adapters.Embedded;

internal sealed class SegmentCoreRepositoryFacade<TContract> : LogRepositoryView<TContract>,
    ISegmentCoreRepositoryMaintenance<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private readonly ISegmentCoreRepositoryMaintenance<TContract> _maintenance;

    internal SegmentCoreRepositoryFacade(IEnvelopeRepository<TContract> repository) : base(repository)
        => _maintenance = Require<ISegmentCoreRepositoryMaintenance<TContract>>();

    public StoragePolicy StoragePolicy => _maintenance.StoragePolicy;
    public SegmentCoreRepositoryOptions Options => _maintenance.Options;
    public SegmentCoreProviderStatus Status => _maintenance.Status;

    public ValueTask<SegmentCoreCheckpointResult> CheckpointAsync(
        CancellationToken cancellationToken = default) =>
        _maintenance.CheckpointAsync(cancellationToken);

    public ValueTask<SegmentCoreCompactionResult> CompactAsync(
        CancellationToken cancellationToken = default) =>
        _maintenance.CompactAsync(cancellationToken);

    public ValueTask<SegmentCoreIntegrityResult> VerifyIntegrityAsync(
        CancellationToken cancellationToken = default) =>
        _maintenance.VerifyIntegrityAsync(cancellationToken);

    public ValueTask<SegmentCoreBackupResult> BackupAsync(
        string destinationDirectory,
        SegmentCoreBackupOptions? options = null,
        CancellationToken cancellationToken = default) =>
        _maintenance.BackupAsync(destinationDirectory, options, cancellationToken);

    public ValueTask<SegmentCoreMigrationResult> MigrateFromAsync(
        string sourceStoreDirectory,
        string sourceVersion,
        SegmentCoreMigrationOptions? options = null,
        CancellationToken cancellationToken = default) =>
        _maintenance.MigrateFromAsync(sourceStoreDirectory, sourceVersion, options, cancellationToken);
}
