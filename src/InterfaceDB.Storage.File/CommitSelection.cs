// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics.Tracing;
using InterfaceDB.Engine.Storage.Files.Contracts;

namespace InterfaceDB.Engine.Storage.Files;

internal static class CommitSelection
{
    internal static StorageCommitInfo Open(string directory, IDurableFileSystem files, StorageLog provider,
        CommitMethod requested, bool writeThrough = false, bool performance = false,
        StorageWriteOptions writes = default, bool directWriterOpened = false)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (!Enum.IsDefined(requested)) throw new ArgumentOutOfRangeException(nameof(requested));
        writes.Validate();
        var fileSystem = files.InspectVolume(directory);
        bool early = writes.Acknowledgement == WriteAcknowledgement.AfterWrite;
        if (writes.Acknowledgement != WriteAcknowledgement.ProviderDefault)
            writeThrough = performance = false;
        var reason = early ? CommitSelectionReason.CallerSelectedAfterWrite
            : performance ? CommitSelectionReason.PerformanceMode
            : writeThrough ? CommitSelectionReason.ExplicitWriteThrough
            : requested == CommitMethod.Conservative ? CommitSelectionReason.Conservative
            : AutomaticReason(directory, files, fileSystem);
        var barrier = early ? CommitBarrier.AfterWrite
            : performance ? CommitBarrier.Performance
            : writeThrough ? CommitBarrier.WriteThrough : CommitBarrier.FullFlush;
        var info = new StorageCommitInfo(requested, barrier, fileSystem, reason)
            { Writes = writes, DirectWriterOpened = directWriterOpened };
        if (CommitEvents.Log.IsEnabled())
        {
            CommitEvents.Log.Selection((int)provider, (int)requested, (int)barrier, (int)fileSystem, (int)reason);
            if (writes != default)
                CommitEvents.Log.Routing((int)provider, (int)writes.Path, directWriterOpened ? 1 : 0);
        }
        return info;
    }

    private static CommitSelectionReason AutomaticReason(string directory, IDurableFileSystem files, StoreFileSystem volume)
    {
        if (volume is not (StoreFileSystem.Ext4 or StoreFileSystem.Xfs or StoreFileSystem.Ntfs or StoreFileSystem.F2fs))
            return CommitSelectionReason.UnsupportedVolume;
        // A provider claim is necessary but insufficient. No physical volume/format combination
        // has passed the destructive qualification suite yet, even when a custom provider opts in.
        try
        {
            return (files.GetCommitCapabilities(directory) & CommitCapabilities.PreparedExtents) == 0
                ? CommitSelectionReason.ProviderUnavailable : CommitSelectionReason.NotQualified;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return CommitSelectionReason.ProviderUnavailable;
        }
    }
}

[EventSource(Name = "InterfaceDB-Storage-Selection")]
internal sealed class CommitEvents : EventSource
{
    internal static readonly CommitEvents Log = new();
    private CommitEvents() { }

    [Event(1, Level = EventLevel.Informational)]
    public void Selection(int provider, int requested, int barrier, int fileSystem, int reason) =>
        WriteEvent(1, provider, requested, barrier, fileSystem, reason);

    [Event(2, Level = EventLevel.Informational)]
    public void Routing(int provider, int requestedPath, int directWriterOpened) =>
        WriteEvent(2, provider, requestedPath, directWriterOpened);

    [Event(3, Level = EventLevel.Informational)]
    public void DirectWrite(int bytes, int bufferedEdges) => WriteEvent(3, bytes, bufferedEdges);
}
