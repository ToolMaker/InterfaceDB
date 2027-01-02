// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Repositories.Adapters.Embedded;

namespace InterfaceDB.Engine.Storage.Titan;

/// <summary>Experimental format and resource bounds. Every commit requests a file durability barrier.</summary>
public sealed record BlockStoreOptions : IRepositoryLimits<BlockStoreOptions>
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

    public int BlockSize { get; init; } = 16 * 1024;
    /// <summary>Concurrent physical read windows per session. The typed policy may lower this limit.</summary>
    public int MaximumParallelReads { get; init; } = 8;
    /// <summary>Optional trusted cache factory. Explicit options take precedence over keyed and global registrations.</summary>
    public IPageCacheFactory? CacheFactory { get; init; }

    BlockStoreOptions IRepositoryLimits<BlockStoreOptions>.WithCacheFactory(IPageCacheFactory? factory)
        => CacheFactory is null && factory is not null ? this with { CacheFactory = factory } : this;

    BlockStoreOptions IRepositoryLimits<BlockStoreOptions>.WithPolicy(int maximum, CommitMethod method, StorageWriteOptions writes)
    {
        int reads = Math.Min(MaximumParallelReads, maximum);
        var resolved = ResolveCommitMethod(method);
        var output = ResolveWrites(writes);
        if (output != Writes) return this with { MaximumParallelReads = reads, CommitMethod = resolved, Writes = output };
        if (resolved != CommitMethod)
            return this with { MaximumParallelReads = reads, CommitMethod = resolved };
        return reads == MaximumParallelReads ? this : this with { MaximumParallelReads = reads };
    }

    public int CacheBytes { get; init; } = 8 * 1024 * 1024;
    public int MaximumRecordBytes { get; init; } = 4 * 1024 * 1024;
    public int MaximumBatchBytes { get; init; } = 32 * 1024 * 1024;
    public int MaximumBatchRecords { get; init; } = 4_096;
    public int MaximumRecords { get; init; } = 1_000_000;
    public int MaximumKeyBytes { get; init; } = 4_096;
    public int ScanBatchRecords { get; init; } = 256;

    /// <summary>Upper bound for independent small indexed reads, subject to the shared decoder and memory limits.</summary>
    public int IndexedReadKeys { get; init; } = 2_048;
    /// <summary>Distinct, already waiting single puts per durable flush. One disables combining.</summary>
    public int MaximumPutsPerFlush { get; init; } = 32;

    internal void Validate()
    {
        if (MaximumParallelReads is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(MaximumParallelReads));
        if (IndexedReadKeys is < 1 or > 2_048) throw new ArgumentOutOfRangeException(nameof(IndexedReadKeys));
        if (MaximumPutsPerFlush is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(MaximumPutsPerFlush));
        if (BlockSize is < 4_096 or > 65_536 || !System.Numerics.BitOperations.IsPow2(BlockSize))
            throw new ArgumentOutOfRangeException(nameof(BlockSize));
        if (CacheBytes < 0 || CacheBytes > 256 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(CacheBytes));
        if (MaximumRecordBytes < 1 || MaximumRecordBytes > 256 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(MaximumRecordBytes));
        if (MaximumBatchBytes < MaximumRecordBytes + MaximumKeyBytes + 12L || MaximumBatchBytes > 512 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(MaximumBatchBytes));
        if (MaximumKeyBytes is < 1 or > 65_536 || MaximumBatchRecords is < 1 or > 65_536
            || MaximumRecords < 1 || ScanBatchRecords is < 1 or > 4_096)
            throw new ArgumentOutOfRangeException(nameof(MaximumBatchRecords));
    }
}

public readonly record struct BlockRecord(string Key, byte[] Payload);

public sealed record BlockStoreStatistics(int Records, long FileBytes, long Commits, long RecoveryPages,
    long PageReads, long CacheHits, int CachedBytes, long TailBytesRemoved, long WindowPageHits)
{
    public long CombinedPuts { get; init; }
    public long SharedFlushes { get; init; }
}

/// <summary>Definitive pre-write rejection. No block data has been submitted for this operation.</summary>
public sealed class BlockStoreAdmissionException(string message) : StorageAdmissionException(message);

/// <summary>Provider-neutral record operations plus diagnostics for this experimental engine.</summary>
public interface IBlockStore : IRecordSession<BlockRecord>
{
    BlockStoreStatistics Statistics { get; }
}
