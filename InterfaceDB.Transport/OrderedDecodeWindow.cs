using System.Runtime.ExceptionServices;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Serialization;

namespace Idb.Transport;

/// <summary>Independent, explicitly approved decodes only. Workers write disjoint slots.
/// Results are consumed in input order after all workers settle.</summary>
internal static class OrderedDecodeWindow
{
    internal static async ValueTask RunAsync(int count, int degree, Action<int> decode, CancellationToken token,
        IReadExecutionPolicy? executionPolicy = null)
    {
        token.ThrowIfCancellationRequested();
        using var reservation = ReadWorkerBudget.Shared.Acquire(ReadWorkKind.EnvelopeMaterialization,
            count, Math.Min(degree, count / 96), executionPolicy);
        var parts = reservation.Degree;
        if (parts < 2)
        {
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                decode(i);
            }
            return;
        }

        // Keep the earliest error in wire order even if a later worker finishes first.
        ExceptionDispatchInfo? first = null;
        var failedAt = count;
        var gate = new Lock();
        await Parallel.ForAsync(0, parts, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = parts },
            (part, ct) =>
            {
                var end = (part + 1) * count / parts;
                for (int i = part * count / parts; i < end && i < Volatile.Read(ref failedAt); i++)
                {
                    ct.ThrowIfCancellationRequested();
                    try { decode(i); }
                    catch (Exception ex)
                    {
                        lock (gate)
                        {
                            if (i < failedAt)
                            {
                                Volatile.Write(ref failedAt, i);
                                first = ExceptionDispatchInfo.Capture(ex);
                            }
                        }
                        break;
                    }
                }
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        first?.Throw();
    }
}
