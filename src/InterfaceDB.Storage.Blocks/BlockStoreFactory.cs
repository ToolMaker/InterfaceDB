// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Files.Segments;
using InterfaceDB.Engine.Storage.Records;

namespace InterfaceDB.Engine.Storage.Titan;

public sealed class BlockStoreFactory : IStorageSessionFactory<BlockStoreOptions, IBlockStore>,
    IOfflineCompactor<BlockStoreOptions>
{
    private readonly IDurableFileSystem _files;
    private readonly ISegmentWindowReader _reader;

    public BlockStoreFactory(IDurableFileSystem? files = null, ISegmentWindowReader? reader = null)
        => (_files, _reader) = (files ?? DurableFileSystem.Instance, reader ?? SegmentWindowReader.Instance);

    public ValueTask<IBlockStore> OpenAsync(string directory, BlockStoreOptions options,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IBlockStore>(Open(directory, options, cancellationToken));

    /// <summary>Pass this factory to the transport's journaled store. It opens its own exclusive session.</summary>
    public IStorageSessionFactory<BlockStoreOptions, IDurableWindowedJournal<BlockRecord, long>> Journal => new JournalFactory(Open);

    private sealed class JournalFactory(Func<string, BlockStoreOptions, CancellationToken, BlockStore> open)
        : IStorageSessionFactory<BlockStoreOptions, IDurableWindowedJournal<BlockRecord, long>>
    {
        public ValueTask<IDurableWindowedJournal<BlockRecord, long>> OpenAsync(string directory,
            BlockStoreOptions options, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IDurableWindowedJournal<BlockRecord, long>>(open(directory, options, cancellationToken));
    }

    private BlockStore Open(string directory, BlockStoreOptions options, CancellationToken cancellationToken)
        => BlockStore.Open(directory, options, _files, _reader, cancellationToken);

    public ValueTask<CompactionResult> CompactAsync(string directory, BlockStoreOptions options,
        CancellationToken cancellationToken = default)
        => BlockStore.CompactAsync(directory, options, _files, _reader, cancellationToken);
}
