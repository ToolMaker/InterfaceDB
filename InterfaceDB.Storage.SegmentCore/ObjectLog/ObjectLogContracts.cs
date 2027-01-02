// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;

public enum ObjectLogDurabilityMode
{
    Performance = 0,
    Durable = 1
}

public enum ObjectLogDurabilityStrategy
{
    ExplicitFlush = 0,
    WriteThrough = 1
}

public enum ObjectLogRecordKind : byte
{
    Put = 1,
    Delete = 2,
    Seal = 3
}

public sealed record ObjectLogProbeOptions
{
    public ObjectLogDurabilityMode DurabilityMode { get; init; } = ObjectLogDurabilityMode.Durable;

    public long MaxSegmentBytes { get; init; } = 64L * 1024 * 1024;

    public int MaximumCombinedWriteBytes { get; init; } = 1024 * 1024;

    public ObjectLogDurabilityStrategy DurabilityStrategy { get; init; } =
        ObjectLogDurabilityStrategy.ExplicitFlush;

    public bool FlushOnDispose { get; init; } = true;

    internal long NormalizedMaxSegmentBytes => Math.Max(MaxSegmentBytes, 4 * 1024);

    internal int NormalizedMaximumCombinedWriteBytes =>
        Math.Clamp(MaximumCombinedWriteBytes, 4 * 1024, ObjectLogFormat.MaximumFrameBytes);
}

public readonly record struct ObjectLogRecordAddress(
    long SegmentId,
    long Offset,
    int FrameLength,
    long Lsn);

public readonly record struct ObjectLogWritePosition(
    long SegmentId,
    long NextOffset,
    long LastLsn,
    uint SegmentHeaderChecksum);

internal readonly record struct ObjectLogReplayRecord(
    ObjectLogRecordKind Kind,
    string Key,
    ObjectLogRecordAddress Address,
    long TransactionId,
    uint DataChecksum);

internal readonly record struct ObjectLogAppendRequest(
    ObjectLogRecordKind Kind,
    string Key,
    ReadOnlyMemory<byte> Payload,
    long TransactionId);

public sealed record ObjectLogRecoveredRecord(
    string Key,
    byte[] Payload,
    ObjectLogRecordAddress Address);

public sealed record ObjectLogRecoveryResult(
    IReadOnlyDictionary<string, ObjectLogRecoveredRecord> Records,
    long LastLsn,
    long ActiveSegmentId,
    string? ActiveSegmentPath,
    long ActiveLength,
    long RepairedTailBytes,
    int IgnoredOrphanSegments,
    uint ActiveSegmentHeaderChecksum)
{
    internal IReadOnlyList<ObjectLogReplayRecord> TransactionRecords { get; init; } = [];

    internal IReadOnlyList<ObjectLogReplayRecord> ReplayRecords { get; init; } = [];

    public static ObjectLogRecoveryResult Empty { get; } = new(
        new Dictionary<string, ObjectLogRecoveredRecord>(StringComparer.Ordinal),
        0,
        0,
        null,
        0,
        0,
        0,
        0);
}

/// <summary>Legacy contract. Keep the original slots so existing explicit implementations remain usable.</summary>
public interface IDurableFileSystem : Files.Contracts.IDurableFileSystem
{
    new string DirectoryFlushStrategy { get; }

    new void FlushFile(SafeFileHandle handle);

    new void FlushDirectory(string directoryPath);

    new void PublishFile(string temporaryPath, string finalPath);

    new void ReplaceFile(string temporaryPath, string finalPath);

    string Files.Contracts.IDurableFileSystem.DirectoryFlushStrategy => DirectoryFlushStrategy;
    void Files.Contracts.IDurableFileSystem.FlushFile(SafeFileHandle file) => FlushFile(file);
    void Files.Contracts.IDurableFileSystem.FlushDirectory(string path) => FlushDirectory(path);
    void Files.Contracts.IDurableFileSystem.PublishFile(string source, string target) => PublishFile(source, target);
    void Files.Contracts.IDurableFileSystem.ReplaceFile(string source, string target) => ReplaceFile(source, target);
}

public sealed class ObjectLogCorruptionException : IOException
{
    public ObjectLogCorruptionException(string message)
        : base(message)
    {
    }
}
