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
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Reporting;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Repositories.Adapters.Embedded;

internal sealed class AtlasCoreRepositoryFacade<TContract> : LogRepositoryView<TContract>,
    IAtlasCoreRepositoryMaintenance<TContract>, IAtlasConcurrentRepositoryMaintenance<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private readonly IAtlasCoreRepositoryMaintenance<TContract> _maintenance;

    internal AtlasCoreRepositoryFacade(IEnvelopeRepository<TContract> repository) : base(repository)
        => _maintenance = Require<IAtlasCoreRepositoryMaintenance<TContract>>();

    public StoragePolicy StoragePolicy => _maintenance.StoragePolicy;
    public AtlasCoreRepositoryOptions Options => _maintenance.Options;
    public AtlasCoreProviderStatus Status => _maintenance.Status;

    public IReadOnlyList<AtlasPartitionInfo> Partitions => _maintenance.Partitions;
    public AtlasPartitionMaintenanceStatistics PartitionMaintenanceStatistics => _maintenance.PartitionMaintenanceStatistics;
    public ValueTask FlushPartitionMaintenanceAsync(CancellationToken cancellationToken = default)
        => _maintenance.FlushPartitionMaintenanceAsync(cancellationToken);
    public ValueTask<AtlasPartitionSplitResult> SplitBucketAsync(string physicalKey, CancellationToken cancellationToken = default)
        => _maintenance.SplitBucketAsync(physicalKey, cancellationToken);

    public ValueTask<AtlasConcurrentCompactionResult> CompactConcurrentAsync(CancellationToken cancellationToken = default) =>
        ((IAtlasConcurrentRepositoryMaintenance<TContract>)_repository).CompactConcurrentAsync(cancellationToken);

    public ValueTask<AtlasCoreCheckpointResult> CheckpointAsync(
        CancellationToken cancellationToken = default) =>
        _maintenance.CheckpointAsync(cancellationToken);

    public ValueTask<AtlasCoreCompactionResult> CompactAsync(
        CancellationToken cancellationToken = default) =>
        _maintenance.CompactAsync(cancellationToken);

    public ValueTask<AtlasCoreIntegrityResult> VerifyIntegrityAsync(
        CancellationToken cancellationToken = default) =>
        _maintenance.VerifyIntegrityAsync(cancellationToken);

    public ValueTask<AtlasCoreBackupResult> BackupAsync(
        string destinationDirectory,
        AtlasCoreBackupOptions? options = null,
        CancellationToken cancellationToken = default) =>
        _maintenance.BackupAsync(destinationDirectory, options, cancellationToken);

    public ValueTask<AtlasCoreMigrationResult> MigrateFromAsync(
        string sourceStoreDirectory,
        string sourceVersion,
        AtlasCoreMigrationOptions? options = null,
        CancellationToken cancellationToken = default) =>
        _maintenance.MigrateFromAsync(sourceStoreDirectory, sourceVersion, options, cancellationToken);
}
