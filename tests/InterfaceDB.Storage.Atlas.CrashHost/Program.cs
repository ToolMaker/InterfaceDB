// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Development.Tests.Storage.Atlas.CrashHost;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args is [_, "restore-segment" or "restore-atlas"])
        {
            var source = Path.Combine(args[0], "backup");
            var destination = Path.Combine(args[0], "restored");
            var cut = new StopBeforePublish();
            if (args[1] == "restore-atlas")
                await AtlasCoreStore.RestoreAsync(source, destination, new AtlasCoreOptions { DurableFileSystem = cut });
            else
                await SegmentCoreStore.RestoreBackupAsync(source, destination, new SegmentCoreOptions { DurableFileSystem = cut });
            return 3;
        }

        // Test-only abrupt process termination: no store disposal/checkpoint is allowed at this cut.
        if (args.Length != 2 || args[1] is not ("children-durable" or "ownership-published")) return 2;
        var options = new AtlasCoreOptions
        {
            Partitioning = new() { EnableAutomaticSplitting = false, SplitAboveLiveRecords = 4,
                MinimumChildRecords = 1, MinimumFreeSpaceReserveBytes = 0 },
            SplitTestHook = stage =>
            {
                if (stage != args[1]) return;
                Console.WriteLine("CUT:" + stage); Console.Out.Flush();
                Process.GetCurrentProcess().Kill();
                Thread.Sleep(Timeout.Infinite);
            }
        };
        await using var store = await AtlasCoreStore.OpenAsync(args[0], options);
        await store.SplitBucketAsync("ABCF000");
        return 3; // Reaching this means the intended crash cut was not exercised.
    }
}

// The final staging flush runs before the no-replace rename on both providers.
internal sealed class StopBeforePublish : IDurableFileSystem, InterfaceDB.Engine.Storage.Files.Contracts.IDurableFileSystem
{
    private static IDurableFileSystem Inner => PlatformDurableFileSystem.Instance;
    public string DirectoryFlushStrategy => Inner.DirectoryFlushStrategy;
    public void FlushFile(SafeFileHandle handle) => Inner.FlushFile(handle);
    public void ReplaceFile(string temporaryPath, string finalPath) => Inner.ReplaceFile(temporaryPath, finalPath);
    public void PublishFile(string temporaryPath, string finalPath) => Inner.PublishFile(temporaryPath, finalPath);
    public void FlushDirectory(string directory)
    {
        Inner.FlushDirectory(directory);
        if (!File.Exists(Path.Combine(directory, "storage-format.manifest"))
            && !File.Exists(Path.Combine(directory, "storage-format.idbatlas"))) return;
        Console.WriteLine("CUT:before-publish");
        Console.Out.Flush();
        Process.GetCurrentProcess().Kill();
        Thread.Sleep(Timeout.Infinite);
    }
}
