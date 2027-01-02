// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Titan;

namespace InterfaceDB.Engine.Storage.Resident;

/// <summary>Composes a resident working set with one exclusively owned durable journal.
/// The journal must also provide IJournalSnapshotSource for generation-specific
/// verification, even when all normal payloads are served from memory.</summary>
public sealed class ResidentStoreFactory<TOptions, TRecord, TCheckpoint> :
    IStorageSessionFactory<TOptions, IResidentStore>, IOfflineCompactor<TOptions>
{
    private readonly IStorageSessionFactory<TOptions, IDurableWindowedJournal<TRecord, TCheckpoint>> _backing;
    private readonly Func<TOptions, ResidentLimits> _limits;
    private readonly IOfflineCompactor<TOptions>? _compactor;
    private readonly ResidentOptions _resident;

    public ResidentStoreFactory(
        IStorageSessionFactory<TOptions, IDurableWindowedJournal<TRecord, TCheckpoint>> backing,
        Func<TOptions, ResidentLimits> limits, ResidentOptions? resident = null,
        IOfflineCompactor<TOptions>? compactor = null)
    {
        _backing = backing ?? throw new ArgumentNullException(nameof(backing));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _compactor = compactor;
        _resident = resident ?? new();
        _resident.Validate();
    }

    public async ValueTask<IResidentStore> OpenAsync(string directory, TOptions options,
        CancellationToken cancellationToken = default)
        => await OpenCoreAsync(directory, options, cancellationToken).ConfigureAwait(false);

    public IStorageSessionFactory<TOptions, IDurableWindowedJournal<ResidentRecord, TCheckpoint>> Journal
        => new JournalFactory(this);

    private sealed class JournalFactory(ResidentStoreFactory<TOptions, TRecord, TCheckpoint> owner)
        : IStorageSessionFactory<TOptions, IDurableWindowedJournal<ResidentRecord, TCheckpoint>>
    {
        public async ValueTask<IDurableWindowedJournal<ResidentRecord, TCheckpoint>> OpenAsync(
            string directory, TOptions options, CancellationToken cancellationToken = default)
            => await owner.OpenCoreAsync(directory, options, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<ResidentStore<TRecord, TCheckpoint>> OpenCoreAsync(
        string directory, TOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var limits = _limits(options);
        limits.Validate();
        var journal = await _backing.OpenAsync(directory, options, token).ConfigureAwait(false);
        try
        {
            if (journal is not IJournalSnapshotSource<TRecord> snapshots)
                throw new NotSupportedException("A resident directory requires a snapshot-capable backing journal.");
            var initial = await ResidentRoot.LoadAsync(journal, limits, _resident, token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new(journal, snapshots, initial, limits, _resident);
        }
        catch
        {
            await journal.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public ValueTask<CompactionResult> CompactAsync(string directory, TOptions options,
        CancellationToken cancellationToken = default)
    {
        _limits(options).Validate();
        return (_compactor ?? throw new NotSupportedException("No offline compactor has been configured."))
            .CompactAsync(directory, options, cancellationToken);
    }
}

public static class ResidentStorage
{
    public static ResidentStoreFactory<BlockStoreOptions, BlockRecord, long> ForBlocks(
        ResidentOptions? resident = null, IDurableFileSystem? files = null, ISegmentWindowReader? reader = null)
    {
        var factory = new BlockStoreFactory(files, reader);
        return new(factory.Journal, Limits, resident, factory);
    }

    public static ResidentStoreFactory<OrderedTreeStoreOptions, OrderedTreeRecord, long> ForOrderedTree(
        ResidentOptions? resident = null, IDurableFileSystem? files = null, ISegmentWindowReader? reader = null)
    {
        var factory = new OrderedTreeStoreFactory(files, reader);
        return new(factory.Journal, Limits, resident, factory);
    }

    internal static ResidentLimits Limits(BlockStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        return new(options.MaximumRecords, options.MaximumKeyBytes, options.MaximumRecordBytes,
            options.MaximumBatchRecords, options.MaximumBatchBytes, options.ScanBatchRecords, options.MaximumPutsPerFlush);
    }

    internal static ResidentLimits Limits(OrderedTreeStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        return new(options.MaximumRecords, options.MaximumKeyBytes, options.MaximumRecordBytes,
            options.MaximumBatchRecords, options.MaximumBatchBytes, options.ScanBatchRecords, options.MaximumPutsPerFlush);
    }
}
