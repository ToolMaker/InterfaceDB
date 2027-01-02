// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace InterfaceDB.Development.Benchmarks.Transactions.ProductionGate;

// Host settings belong in every report. Never change the GC policy of an application.
internal static class GateRuntime
{
    internal static object Capture()
    {
        using var process = Process.GetCurrentProcess();
        return new
        {
            Framework = RuntimeInformation.FrameworkDescription,
            Environment.ProcessorCount,
            GCSettings.IsServerGC,
            RequestedHeapCountHex = Environment.GetEnvironmentVariable("DOTNET_GCHeapCount"),
            process.PeakWorkingSet64,
            Gen0Collections = GC.CollectionCount(0),
            Gen1Collections = GC.CollectionCount(1),
            Gen2Collections = GC.CollectionCount(2)
        };
    }
}
