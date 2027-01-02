// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Contracts;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Envelopes;

internal interface IScalarNotificationValues
{
    object?[] Values { get; }
}

internal sealed class ScalarNotificationSnapshot<T>(ICommittedEnvelopeSnapshot<T> encoded, object?[] values)
    : ICommittedEnvelopeSnapshot<T>, IScalarNotificationValues where T : class, IStoredContract<T>
{
    public object?[] Values => values;
    public int ByteLength => encoded.ByteLength;
    public T Materialize(bool attachEnvelope = true) => encoded.Materialize(attachEnvelope);
}

// Active subscribers request encoded results from the write path. No read after commit can substitute a later writer's values.
internal sealed class CommittedWriteCapture<T> : IDisposable where T : class, IStoredContract<T>
{
    private static readonly AsyncLocal<CommittedWriteCapture<T>?> Current = new();
    private readonly CommittedWriteCapture<T>? _previous;
    private readonly ConcurrentDictionary<IObjectEnvelope<T>, ICommittedEnvelopeSnapshot<T>> _snapshots = new(ReferenceEqualityComparer.Instance);
    private ConcurrentDictionary<IObjectEnvelope<T>, ICommittedEnvelopeSnapshot<T>>? _before;
    private readonly int[]? _slots;
    private CommittedWriteCapture(int[]? slots) { _slots = slots; _previous = Current.Value; Current.Value = this; }
    internal static CommittedWriteCapture<T> Begin(int[]? slots = null) => new(slots);
    internal static bool Enabled => Current.Value is not null;
    internal static void Remember(IObjectEnvelope<T> envelope, ICommittedEnvelopeSnapshot<T> snapshot)
    {
        if (Current.Value is { } capture) capture._snapshots[envelope] = snapshot;
    }
    internal static void Remember(
        IObjectEnvelope<T> envelope,
        byte[] payload,
        IObjectSerializer<T> serializer,
        IEnvelopeLifecycle<T> lifecycle,
        byte[]? associatedData = null, object?[]? indexValues = null)
    {
        if (Current.Value is not { } capture) return;
        ICommittedEnvelopeSnapshot<T> snapshot = new CommittedEnvelopeSnapshot<T>(payload, serializer, lifecycle,
            envelope.EnvelopeCacheKey, envelope.Location, associatedData);
        if (indexValues is not null && capture._slots is { } slots)
        {
            var fields = new object?[slots.Length];
            for (int i = 0; i < fields.Length; i++) fields[i] = indexValues[slots[i]];
            snapshot = new ScalarNotificationSnapshot<T>(snapshot, fields);
        }
        capture._snapshots[envelope] = snapshot;
    }
    internal static ICommittedEnvelopeSnapshot<T>? Find(IObjectEnvelope<T>? envelope)
        => envelope is not null && Current.Value is { } capture && capture._snapshots.TryGetValue(envelope, out var snapshot) ? snapshot : null;
    internal static void RememberBefore(IObjectEnvelope<T> envelope, ICommittedEnvelopeSnapshot<T> snapshot)
    {
        if (Current.Value is not { } capture) return;
        var map = LazyInitializer.EnsureInitialized(ref capture._before,
            static () => new ConcurrentDictionary<IObjectEnvelope<T>, ICommittedEnvelopeSnapshot<T>>(ReferenceEqualityComparer.Instance));
        map[envelope] = snapshot;
    }
    internal static ICommittedEnvelopeSnapshot<T>? FindBefore(IObjectEnvelope<T>? envelope)
        => envelope is not null && Current.Value?._before is { } map && map.TryGetValue(envelope, out var snapshot) ? snapshot : null;
    public void Dispose() => Current.Value = _previous;
}
