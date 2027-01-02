// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

// Runtime publication order only, never a public version token or persisted field.
internal static class EnvelopeCommitOrder
{
    private sealed record Order(long Value);
    private static readonly ConditionalWeakTable<object, Order> Orders = new();
    private static long _next;
    internal static long Get(object? envelope) => envelope is IEnvelopeRuntimeState state
        ? state.CommitOrder
        : envelope is not null && Orders.TryGetValue(envelope, out var order) ? order.Value : 0;
    // Reserve before an asynchronous external refresh. A newer in-process commit
    // must outrank this read even if its callback finishes first.
    internal static long Reserve() => Interlocked.Increment(ref _next);
    internal static void Stamp(object envelope)
    {
        if (envelope is IEnvelopeRuntimeState state) state.CommitOrder = Reserve();
        else lock (Orders) { Orders.Remove(envelope); Orders.Add(envelope, new(Reserve())); }
    }
    internal static void Copy(object source, object target)
    {
        var order = Get(source);
        if (order == 0) return;
        if (target is IEnvelopeRuntimeState state) state.CommitOrder = order;
        else lock (Orders) { Orders.Remove(target); Orders.Add(target, new(order)); }
    }
}
