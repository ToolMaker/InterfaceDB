namespace Idb.Libraries.Implementation.Serialization;

// Physical limits shared by the log readers. Coalescing fewer gaps reduces unused
// bytes on sparse requests. Never widen a provider's configured gap or window.
internal static class BulkReadWindow
{
    internal static int WorkerSpan(int maximumWindowBytes) => Math.Min(4 * 1024 * 1024, maximumWindowBytes);

    internal static int MaximumGap(int configuredBytes, bool synchronous, long span, int count)
    {
        // Limit read amplification for groups of small, widely separated frames.
        // Preserve ordinary coalescing for asynchronous reads, short or dense groups.
        const int minimumGroup = 32;
        const int sparseSpacing = 4096;
        return synchronous && count >= minimumGroup && span > (long)sparseSpacing * count
            ? Math.Min(configuredBytes, 8192) : configuredBytes;
    }
}
