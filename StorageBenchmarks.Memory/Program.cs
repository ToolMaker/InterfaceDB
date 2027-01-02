// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Development.Benchmarks.Memory;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        if (args is ["serve", var profile] && Environment.GetEnvironmentVariable("IDB_ISOLATED_MEMORY_FIXTURE") == "1"
            && OperatingSystem.IsLinux())
        {
            await CacheFixtureServer.Run(profile);
            return;
        }
        if (args.Length != 4 || !int.TryParse(args[2], out int rows) || rows is < 128 or > 10000)
            throw new ArgumentException("Usage: hot|local|tcp|recover|native <mode> <128..10000> <output>");
        if (args[0] is "tcp" or "recover")
        {
            await Scenario.Execute(args[0] == "recover", args[1], rows, Path.GetFullPath(args[3]));
            return;
        }
        if (args[0] is not ("local" or "native" or "hot")) throw new ArgumentException("Unknown benchmark.");
        var parent = Path.Combine(OperatingSystem.IsWindows() ? @"C:\Temp" : Path.GetTempPath(), "InterfaceDB-MemoryBench");
        var project = Directory.CreateDirectory(parent);
        if (project.LinkTarget is not null || project.Parent?.LinkTarget is not null)
            throw new IOException("Unexpected link in benchmark root.");
        var temp = Directory.CreateDirectory(Path.Combine(parent, Guid.NewGuid().ToString("N")));
        try
        {
            if (args[0] == "hot")
            {
                await HotCache.Run(temp.FullName, rows, Path.GetFullPath(args[3]), args[1]);
                return;
            }
            if (args[0] == "native")
            {
                if (args[1] is not ("composition" or "composition-scalar" or "managed" or "peers" or "peers-scalar" or "index-restart"))
                    throw new ArgumentException("Expected native composition, composition-scalar, managed, peers, peers-scalar or index-restart.");
                await NativeComparison.Run(temp.FullName, rows, Path.GetFullPath(args[3]), args[1]);
                return;
            }
            // JIT the same actions on a disjoint dataset before the measured pass.
            await Workload.Local(Path.Combine(temp.FullName, "warmup"), "", args[1], 128);
            await Workload.Local(Path.Combine(temp.FullName, "run"), Path.GetFullPath(args[3]), args[1], rows);
        }
        finally
        {
            if (temp.Parent?.FullName != Path.GetFullPath(parent) || !Guid.TryParseExact(temp.Name, "N", out _)
                || temp.LinkTarget != null || temp.Parent.LinkTarget != null || HasLink(temp))
                throw new IOException("Unexpected benchmark path.");
            temp.Delete(true);
        }

        static bool HasLink(DirectoryInfo path) => path.EnumerateFileSystemInfos().Any(f =>
            f.Attributes.HasFlag(FileAttributes.ReparsePoint) || f is DirectoryInfo d && HasLink(d));
    }
}
