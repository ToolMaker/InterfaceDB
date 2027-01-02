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
using InterfaceDB.Repositories.Adapters.Embedded;

namespace InterfaceDB.Engine.Storage.Orion;

/// <summary>Bounds for the independent, copy-on-write ordered storage experiment.</summary>
public sealed record OrderedTreeStoreOptions : IRepositoryLimits<OrderedTreeStoreOptions>
{
    private CommitMethod? _commitMethod;
    /// <summary>Explicit engine choices take precedence over an embedded repository's storage policy.</summary>
    public CommitMethod CommitMethod
    {
        get => _commitMethod ?? CommitMethod.Conservative;
        init => _commitMethod = Enum.IsDefined(value) ? value : throw new ArgumentOutOfRangeException(nameof(CommitMethod));
    }

    internal CommitMethod ResolveCommitMethod(CommitMethod policy) => _commitMethod ?? policy;

    private StorageWriteOptions? _writes;
    /// <summary>Explicit engine options take precedence over the repository's write settings.</summary>
    public StorageWriteOptions Writes
    {
        get => _writes ?? default;
        init { value.Validate(); _writes = value; }
    }

    internal StorageWriteOptions ResolveWrites(StorageWriteOptions policy) => _writes ?? policy;

    /// <summary>Target for a packed leaf. An unusually long single key may need a larger leaf.</summary>
    public int LeafBytes { get; init; } = 8_192;
    /// <summary>Concurrent physical read windows per session. The typed policy may lower this limit.</summary>
    public int MaximumParallelReads { get; init; } = 8;
    /// <summary>Optional trusted cache factory. Explicit options take precedence over keyed and global registrations.</summary>
    public IPageCacheFactory? CacheFactory { get; init; }

    OrderedTreeStoreOptions IRepositoryLimits<OrderedTreeStoreOptions>.WithCacheFactory(IPageCacheFactory? factory)
        => CacheFactory is null && factory is not null ? this with { CacheFactory = factory } : this;

    OrderedTreeStoreOptions IRepositoryLimits<OrderedTreeStoreOptions>.WithPolicy(int maximum, CommitMethod method, StorageWriteOptions writes)
    {
        int reads = Math.Min(MaximumParallelReads, maximum);
        var resolved = ResolveCommitMethod(method);
        var output = ResolveWrites(writes);
        if (output != Writes) return this with { MaximumParallelReads = reads, CommitMethod = resolved, Writes = output };
        if (resolved != CommitMethod)
            return this with { MaximumParallelReads = reads, CommitMethod = resolved };
        return reads == MaximumParallelReads ? this : this with { MaximumParallelReads = reads };
    }

    /// <summary>Budget for decoded leaves. Includes encoded bytes and an estimate for entries and keys.</summary>
    public int CacheBytes { get; init; } = 8 * 1024 * 1024;
    public int MaximumRecordBytes { get; init; } = 4 * 1024 * 1024;
    public int MaximumBatchBytes { get; init; } = 32 * 1024 * 1024;
    /// <summary>Hard bound on the complete physical transaction, including rewritten nodes.</summary>
    public int MaximumCommitBytes { get; init; } = 128 * 1024 * 1024;
    public int MaximumBatchRecords { get; init; } = 4_096;
    public int MaximumRecords { get; init; } = 1_000_000;
    public int MaximumKeyBytes { get; init; } = 4_096;
    public int ScanBatchRecords { get; init; } = 256;
    public int IndexedReadKeys { get; init; } = 2_048;
    public int MaximumPutsPerFlush { get; init; } = 32;

    internal int InlineBytes => LeafBytes / 4;
    internal int LargestLeaf => Math.Max(LeafBytes, MaximumKeyBytes + InlineBytes + 24);

    internal void Validate()
    {
        if (MaximumParallelReads is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(MaximumParallelReads));
        if (LeafBytes is < 1_024 or > 65_536 || !System.Numerics.BitOperations.IsPow2(LeafBytes))
            throw new ArgumentOutOfRangeException(nameof(LeafBytes));
        if (CacheBytes is < 0 or > 256 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(CacheBytes));
        if (MaximumRecordBytes is < 1 or > 64 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(MaximumRecordBytes));
        if (MaximumKeyBytes is < 1 or > 65_535) throw new ArgumentOutOfRangeException(nameof(MaximumKeyBytes));
        if (MaximumBatchBytes < MaximumRecordBytes + MaximumKeyBytes + 12L || MaximumBatchBytes > 128 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(MaximumBatchBytes));
        if (MaximumCommitBytes < MaximumBatchBytes || MaximumCommitBytes > 512 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(MaximumCommitBytes));
        if (MaximumBatchRecords is < 1 or > 65_536) throw new ArgumentOutOfRangeException(nameof(MaximumBatchRecords));
        if (MaximumRecords < 1) throw new ArgumentOutOfRangeException(nameof(MaximumRecords));
        if (ScanBatchRecords is < 1 or > 4_096) throw new ArgumentOutOfRangeException(nameof(ScanBatchRecords));
        if (IndexedReadKeys is < 1 or > 2_048) throw new ArgumentOutOfRangeException(nameof(IndexedReadKeys));
        if (MaximumPutsPerFlush is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(MaximumPutsPerFlush));
    }
}

public readonly record struct OrderedTreeRecord(string Key, byte[] Payload);

public sealed record OrderedTreeStatistics(int Records, int Height, long FileBytes, long Commits, long TailBytesRemoved,
    long LeafReads, long LeafCacheHits, int CacheChargeBytes, long OverflowReads, long CombinedPuts, long SharedFlushes);

/// <summary>A range over physical keys, in .NET ordinal order. Both null bounds mean all keys.</summary>
public interface IOrderedTreeStore : IRecordSession<OrderedTreeRecord>
{
    OrderedTreeStatistics Statistics { get; }
    IAsyncEnumerable<OrderedTreeRecord> StreamRangeAsync(string? fromInclusive, string? toExclusive,
        CancellationToken cancellationToken = default);
}

public sealed class OrderedTreeStoreFactory : IStorageSessionFactory<OrderedTreeStoreOptions, IOrderedTreeStore>,
    IOfflineCompactor<OrderedTreeStoreOptions>
{
    private readonly IDurableFileSystem _files;
    private readonly ISegmentWindowReader _reader;

    public OrderedTreeStoreFactory(IDurableFileSystem? files = null, ISegmentWindowReader? reader = null)
        => (_files, _reader) = (files ?? DurableFileSystem.Instance, reader ?? SegmentWindowReader.Instance);

    public ValueTask<IOrderedTreeStore> OpenAsync(string directory, OrderedTreeStoreOptions options,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IOrderedTreeStore>(OrderedTreeStore.Open(directory, options, _files, _reader, cancellationToken));

    /// <summary>Opens a dedicated, exclusively owned transport journal over the ordered tree.</summary>
    public IStorageSessionFactory<OrderedTreeStoreOptions, IDurableWindowedJournal<OrderedTreeRecord, long>> Journal
        => new JournalFactory(_files, _reader);

    private sealed class JournalFactory(IDurableFileSystem files, ISegmentWindowReader reader)
        : IStorageSessionFactory<OrderedTreeStoreOptions, IDurableWindowedJournal<OrderedTreeRecord, long>>
    {
        public ValueTask<IDurableWindowedJournal<OrderedTreeRecord, long>> OpenAsync(
            string directory, OrderedTreeStoreOptions options, CancellationToken cancellationToken = default)
            => WindowedJournal<OrderedTreeRecord, long>.OpenAsync(
                OrderedTreeStore.Open(directory, options, files, reader, cancellationToken), cancellationToken,
                new(options.MaximumRecords, options.MaximumBatchRecords,
                    Math.Min(options.MaximumBatchBytes, options.MaximumCommitBytes), options.MaximumKeyBytes));
    }

    public ValueTask<CompactionResult> CompactAsync(string directory, OrderedTreeStoreOptions options,
        CancellationToken cancellationToken = default)
        => OrderedTreeStore.CompactAsync(directory, options, _files, _reader, cancellationToken);
}
