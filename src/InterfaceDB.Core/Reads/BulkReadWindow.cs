// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Reads;

// Physical limits shared by the log readers. Coalescing fewer gaps reduces unused
// bytes on sparse requests. Never widen a provider's configured gap or window.
public static class BulkReadWindow
{
    public static int WorkerSpan(int maximumWindowBytes) => Math.Min(4 * 1024 * 1024, maximumWindowBytes);

    /// <summary>
    /// Extend a physical window only for a nearby validated frame. The first frame may
    /// already exceed the coalescing limit and is always read on its own in that case.
    /// </summary>
    public static bool TryExtend(long start, ref long end, long nextStart, int length, int maximumGap,
        int maximumWindowBytes)
    {
        var nextEnd = checked(nextStart + length);
        if (nextStart < start || nextStart - end > maximumGap || nextEnd - start > maximumWindowBytes)
            return false;
        end = Math.Max(end, nextEnd);
        return true;
    }

    public static int MaximumGap(int configuredBytes, bool synchronous, long span, int count)
    {
        // Limit read amplification for groups of small, widely separated frames.
        // Preserve ordinary coalescing for asynchronous reads, short or dense groups.
        const int minimumGroup = 32;
        const int sparseSpacing = 4096;
        return synchronous && count >= minimumGroup && span > (long)sparseSpacing * count
            ? Math.Min(configuredBytes, 8192) : configuredBytes;
    }
}
