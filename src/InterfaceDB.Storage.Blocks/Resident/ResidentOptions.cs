// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Records;

namespace InterfaceDB.Engine.Storage.Resident;

/// <summary>Choose which encoded values to retain in the committed directory.
/// A policy must be deterministic, thread-safe and independent of application identities.</summary>
public interface IResidentPayloadPolicy
{
    bool Retain(int encodedPayloadBytes);
}

/// <summary>Resident directory with small values inline and larger values referenced
/// through an immutable view of the backing journal.</summary>
public sealed class InlinePayloads : IResidentPayloadPolicy
{
    public int MaximumInlineBytes { get; }
    public InlinePayloads(int maximumInlineBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumInlineBytes);
        MaximumInlineBytes = maximumInlineBytes;
    }
    public bool Retain(int encodedPayloadBytes) => encodedPayloadBytes <= MaximumInlineBytes;
}

/// <summary>Opt-in committed directory. Bounds are logical retained bytes,
/// including eight framing bytes and the UTF-8 key per record. They exclude CLR overhead,
/// the underlying journal, caller buffers and previous generations held by readers.</summary>
public sealed record ResidentOptions
{
    /// <summary>Omit to keep all payloads. Supplying a policy requires native snapshots.</summary>
    public IResidentPayloadPolicy? PayloadPolicy { get; init; }
    public long MaximumResidentBytes { get; init; } = 64L * 1024 * 1024;
    public int MaximumPinnedSnapshots { get; init; } = 128;
    public int MaximumPendingTransactions { get; init; } = 64;
    public long MaximumPendingBytes { get; init; } = 64L * 1024 * 1024;
    /// <summary>Only combine disjoint work already queued. Set to one to disable grouping.</summary>
    public int MaximumTransactionsPerFlush { get; init; } = 16;

    internal void Validate()
    {
        if (MaximumResidentBytes <= 0) throw new ArgumentOutOfRangeException(nameof(MaximumResidentBytes));
        if (MaximumPinnedSnapshots <= 0) throw new ArgumentOutOfRangeException(nameof(MaximumPinnedSnapshots));
        if (MaximumPendingTransactions is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(MaximumPendingTransactions));
        if (MaximumPendingBytes <= 0) throw new ArgumentOutOfRangeException(nameof(MaximumPendingBytes));
        if (MaximumTransactionsPerFlush is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(MaximumTransactionsPerFlush));
    }
}

/// <summary>Physical provider bounds used for early admission and bounded opening reads.
/// The durable provider still enforces its own limits on the physical commit.</summary>
public sealed record ResidentLimits(int MaximumRecords, int MaximumKeyBytes, int MaximumRecordBytes,
    int MaximumBatchRecords, int MaximumBatchBytes, int ScanBatchRecords, int MaximumPutsPerFlush)
{
    internal void Validate()
    {
        if (MaximumRecords < 1 || MaximumKeyBytes < 1 || MaximumRecordBytes < 1 ||
            MaximumBatchRecords < 1 || MaximumBatchBytes < 12L + MaximumKeyBytes + MaximumRecordBytes ||
            ScanBatchRecords < 1 || MaximumPutsPerFlush < 1)
            throw new ArgumentException("Invalid backing journal limits.");
    }
}

public readonly record struct ResidentRecord(string Key, byte[] Payload);

/// <summary>Session-local counters. A publication counts one successful backing batch,
/// irrespective of the number of independent requests it satisfied.</summary>
public readonly record struct ResidentStatistics(int Records, int ReferencedRecords, long EncodedBytes, long Publications,
    long Transactions, long SharedPublications, int PinnedSnapshots, int PendingTransactions);

public interface IResidentStore : IRecordSession<ResidentRecord>, IJournalSnapshotSource<ResidentRecord>
{
    ResidentStatistics Statistics { get; }
}

public sealed class ResidentAdmissionException(string message) : StorageAdmissionException(message);
