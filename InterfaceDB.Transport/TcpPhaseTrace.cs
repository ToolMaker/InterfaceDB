// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace InterfaceDB.Networking.Tcp;

/// <summary>Optional EventPipe/ETW timings, independent of completed-operation
/// counters. Payloads contain only operation codes, counts, sizes and TimeSpan ticks.</summary>
[EventSource(Name = "InterfaceDB-Transport-Phases")]
internal sealed class TcpPhaseTrace : EventSource
{
    internal static readonly TcpPhaseTrace Log = new();
    private TcpPhaseTrace() { }

    [NonEvent]
    internal long Start() => IsEnabled(EventLevel.Verbose, EventKeywords.None) ? Stopwatch.GetTimestamp() : 0;

    [Event(1, Level = EventLevel.Verbose)]
    public void SearchIndex(long elapsedTicks) => WriteEvent(1, elapsedTicks);

    [Event(2, Level = EventLevel.Verbose)]
    public void SearchPage(long payloadTicks, long assemblyTicks) => WriteEvent(2, payloadTicks, assemblyTicks);

    [Event(3, Level = EventLevel.Verbose)]
    public void JournalGate(long waitTicks) => WriteEvent(3, waitTicks);

    [Event(4, Level = EventLevel.Verbose)]
    public void SearchDrain(long waitTicks) => WriteEvent(4, waitTicks);

    [Event(5, Level = EventLevel.Verbose)]
    public void SearchIndexWait(long waitTicks) => WriteEvent(5, waitTicks);

    // Zero is admission, 100 is release. Other values are EncodedStoreCommand.
    // An attached or pipelined reply costs a receive but no new client turn.
    internal const int Admission = 0, Release = 100;

    [Event(6, Level = EventLevel.Verbose)]
    public void ReplyWait(long operation, long dependent, long elapsedTicks)
        => WriteEvent(6, operation, dependent, elapsedTicks);

    [Event(7, Level = EventLevel.Verbose)]
    public void FrameWrite(long firstKind, long frames, long bytes)
        => WriteEvent(7, firstKind, frames, bytes);

    [Event(8, Level = EventLevel.Verbose)]
    public void UpdatePreparation(long elapsedTicks) => WriteEvent(8, elapsedTicks);

    [Event(9, Level = EventLevel.Verbose)]
    public void UpdateQueue(long waitTicks, long members) => WriteEvent(9, waitTicks, members);

    [Event(10, Level = EventLevel.Verbose)]
    public void UpdateDispatch(long members, long payloadBytes) => WriteEvent(10, members, payloadBytes);

    [Event(11, Level = EventLevel.Verbose)]
    public void HistoryRead(long bytes, long decodes) => WriteEvent(11, bytes, decodes);

    [Event(12, Level = EventLevel.Verbose)]
    public void HistoryCommit(long bytes, long entries) => WriteEvent(12, bytes, entries);

    // Acquisition on one client repository instance is separate from the host's
    // admission decision. Neither event identifies a repository or a principal.
    [Event(13, Level = EventLevel.Verbose)]
    public void RepositoryAdmission(long elapsedTicks) => WriteEvent(13, elapsedTicks);

    [Event(14, Level = EventLevel.Verbose)]
    public void HostAdmission(long path, long decision, long elapsedTicks) => WriteEvent(14, path, decision, elapsedTicks);

    // Pending work overlaps the acknowledgement interval, so do not add it twice.
    [Event(15, Level = EventLevel.Verbose)]
    public void BatchVerification(long rows, long pending, long elapsedTicks) => WriteEvent(15, rows, pending, elapsedTicks);

    [Event(16, Level = EventLevel.Verbose)]
    public void HistoryLayout(long bytes, long retainedBytes, long newEntries) => WriteEvent(16, bytes, retainedBytes, newEntries);

    // These are application-stream boundaries. A successful read includes TLS
    // processing and scheduling. A completed send does not imply remote receipt.
    [Event(17, Level = EventLevel.Verbose)]
    public void FrameRead(long kind, long operation, long bytes, long firstReadTicks,
        long remainingHeaderTicks, long bodyTicks, long verifyAndDecodeTicks)
        => WriteEvent(17, kind, operation, bytes, firstReadTicks, remainingHeaderTicks, bodyTicks, verifyAndDecodeTicks);

    [Event(18, Level = EventLevel.Verbose)]
    public void FrameSend(long firstKind, long bytes, long elapsedTicks)
        => WriteEvent(18, firstKind, bytes, elapsedTicks);

    // One observation per body, even for a large or heavily fragmented frame.
    [Event(19, Level = EventLevel.Verbose)]
    public void FrameBodyRead(long reads, long longestOffset, long longestBytes, long longestTicks)
        => WriteEvent(19, reads, longestOffset, longestBytes, longestTicks);

    [Event(20, Level = EventLevel.Informational)]
    public void HistorySelection(long requested, long effective, long reason)
        => WriteEvent(20, requested, effective, reason);
}
