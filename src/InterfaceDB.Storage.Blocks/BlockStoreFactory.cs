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
    private readonly TimeProvider _clock;

    public BlockStoreFactory(IDurableFileSystem? files = null, ISegmentWindowReader? reader = null)
        : this(files, reader, TimeProvider.System) { }

    public BlockStoreFactory(IDurableFileSystem? files, ISegmentWindowReader? reader, TimeProvider clock)
        => (_files, _reader, _clock) = (files ?? DurableFileSystem.Instance, reader ?? SegmentWindowReader.Instance,
            clock ?? throw new ArgumentNullException(nameof(clock)));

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
        => BlockStore.Open(directory, options, _files, _reader,
            options?.Edition == TitanEdition.Community ? () => new CommunityAdmission(_clock) : null, cancellationToken);

    public ValueTask<CompactionResult> CompactAsync(string directory, BlockStoreOptions options,
        CancellationToken cancellationToken = default)
        => BlockStore.CompactAsync(directory, options, _files, _reader, cancellationToken);
}
