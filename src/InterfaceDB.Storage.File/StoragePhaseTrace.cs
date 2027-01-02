// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;

namespace InterfaceDB.Engine.Storage.Files;

// Numeric codes are stable across EventPipe and ETW. No filename, scope or key
// is a dimension. A write-through barrier is included in the write duration.
internal enum StorageLog
{
    FileProposal = 1,
    SegmentData = 2,
    SegmentCommit = 3,
    AtlasGroup = 4,
    AtlasCommit = 5,
    Titan = 6,
    OrderedTree = 7,
    SegmentMutationWal = 8
}
internal enum StorageBarrier { Flush = 1, WriteThrough, Publication, Directory }

[EventSource(Name = "InterfaceDB-Storage-Phases")]
internal sealed class StoragePhaseTrace : EventSource
{
    internal static readonly StoragePhaseTrace Log = new();
    private StoragePhaseTrace() { }

    [NonEvent, MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long Start() => Log.IsEnabled(EventLevel.Verbose, EventKeywords.None) ? Stopwatch.GetTimestamp() : 0;

    // The participating writes append at the logical end (or create a proposal).
    // The filesystem may already have reserved physical blocks. There is no
    // second syscall to measure growth separately from the extending write.
    [Event(1, Level = EventLevel.Verbose)]
    public void GrowingWrite(long file, long bytes, long elapsedTicks) => WriteEvent(1, file, bytes, elapsedTicks);

    [Event(2, Level = EventLevel.Verbose)]
    public void Barrier(long file, long kind, long elapsedTicks) => WriteEvent(2, file, kind, elapsedTicks);

    [Event(3, Level = EventLevel.Verbose)]
    public void ProposalScan(long requests, long elapsedTicks) => WriteEvent(3, requests, elapsedTicks);

    [NonEvent]
    internal static void Written(StorageLog file, int bytes, long start, bool writeThrough = false)
    {
        if (start == 0) return;
        long ticks = Stopwatch.GetElapsedTime(start).Ticks;
        Log.GrowingWrite((long)file, bytes, ticks);
        if (writeThrough) Log.Barrier((long)file, (long)StorageBarrier.WriteThrough, ticks);
    }

    [NonEvent]
    internal static void StreamWritten(Stream stream, long start, bool writeThrough)
    {
        if (start == 0) return;
        try
        {
            if (stream.CanSeek) Written(StorageLog.FileProposal, checked((int)stream.Position), start, writeThrough);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // An optional stream counter cannot change the outcome of a save.
        }
    }

    [NonEvent]
    internal static void Flushed(StorageLog file, long start, StorageBarrier kind = StorageBarrier.Flush)
    {
        if (start != 0) Log.Barrier((long)file, (long)kind, Stopwatch.GetElapsedTime(start).Ticks);
    }

    [NonEvent]
    internal static void Scanned(long start, int requests)
    {
        if (start != 0) Log.ProposalScan(requests, Stopwatch.GetElapsedTime(start).Ticks);
    }
}
