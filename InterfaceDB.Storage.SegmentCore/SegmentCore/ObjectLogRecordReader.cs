// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using InterfaceDB.Engine.Maintenance;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;
using Microsoft.Win32.SafeHandles;
using ISegmentWindowReader = InterfaceDB.Engine.Storage.Files.Contracts.ISegmentWindowReader;

namespace InterfaceDB.Engine.Storage.SegmentCore;

internal sealed class ObjectLogRecordReader : IDisposable
{
    private readonly string _rootDirectory;
    private readonly SegmentCoreReadOptions _options;
    private readonly Dictionary<SegmentKey, Entry> _handles = new();
    private readonly LinkedList<Entry> _idle = new();
    private readonly SemaphoreSlim _slots;
    internal int OpenHandleCount { get { lock (_handles) return _handles.Count; } }
    private int _disposed;

    public ObjectLogRecordReader(string rootDirectory, SegmentCoreReadOptions options)
    {
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _slots = new(options.MaximumOpenReadHandles, options.MaximumOpenReadHandles);
    }

    public ValueTask<byte[]> ReadPayloadAsync(
        string expectedKey,
        StripedObjectLogRecordAddress locator,
        CancellationToken cancellationToken = default,
        byte[]? immutableCandidate = null)
        => ReadPointAsync(expectedKey, locator, cancellationToken, new(immutableCandidate));

    internal async ValueTask<byte[]> ReadPointAsync(
        string expectedKey, StripedObjectLogRecordAddress locator, CancellationToken cancellationToken, RecordPayloadRead request)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedKey);
        var address = locator.Address;
        if (locator.Stripe < 0
            || address.SegmentId is 0 or long.MinValue
            || address.Offset < ObjectLogFormat.SegmentHeaderSize
            || address.FrameLength < ObjectLogFormat.FrameHeaderSize + ObjectLogFormat.FrameFooterSize
            || address.FrameLength > ObjectLogFormat.MaximumFrameBytes)
        {
            throw new ObjectLogCorruptionException($"Primary index contains an invalid locator for '{expectedKey}'.");
        }

        if (_options.SynchronousPointReadMaximumBytes > 0
            && address.FrameLength <= _options.SynchronousPointReadMaximumBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var segment = await AcquireAsync(new(locator.Stripe, address.SegmentId, false), cancellationToken).ConfigureAwait(false);
            var rented = ArrayPool<byte>.Shared.Rent(address.FrameLength);
            try
            {
                var frame = rented.AsSpan(0, address.FrameLength);
                ReadExactly(segment.Handle, frame, address.Offset, segment.Path, cancellationToken);
                return ReadValidatedPayload(expectedKey, address, frame, segment.Path, request);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: false);
            }
        }

        using var asynchronousSegment = await AcquireAsync(new(locator.Stripe, address.SegmentId, true), cancellationToken).ConfigureAwait(false);
        return await ReadPayloadAsynchronouslyAsync(
            expectedKey,
            address,
            asynchronousSegment.Handle,
            asynchronousSegment.Path,
            cancellationToken, request).ConfigureAwait(false);
    }

    internal async ValueTask<byte[]> ReadPayloadBudgetedAsync(string key, StripedObjectLogRecordAddress locator,
        IMaintenanceBudget budget, CancellationToken token)
    {
        ValidateLocator(key, locator);
        var rented = ArrayPool<byte>.Shared.Rent(locator.Address.FrameLength);
        try
        {
            var chunkSize = (int)Math.Min(64 * 1024, budget.MaximumWorkUnitBytes);
            for (var offset = 0; offset < locator.Address.FrameLength; offset += chunkSize)
            {
                var count = Math.Min(chunkSize, locator.Address.FrameLength - offset);
                using var admission = await budget.AcquireAsync(count, token).ConfigureAwait(false);
                using var segment = await AcquireAsync(new(locator.Stripe, locator.Address.SegmentId, true), token).ConfigureAwait(false);
                await ReadExactlyAsync(segment.Handle, rented.AsMemory(offset, count), locator.Address.Offset + offset,
                    segment.Path, token).ConfigureAwait(false);
            }
            return ReadValidatedPayload(key, locator.Address, rented.AsSpan(0, locator.Address.FrameLength), SegmentCoreIndependentFiles.Resolve(_rootDirectory, locator.Stripe, locator.Address.SegmentId));
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    private async ValueTask<byte[]> ReadPayloadAsynchronouslyAsync(
        string expectedKey,
        ObjectLogRecordAddress address,
        SafeFileHandle handle,
        string path,
        CancellationToken cancellationToken,
        RecordPayloadRead request)
    {
        var rented = ArrayPool<byte>.Shared.Rent(address.FrameLength);
        try
        {
            var frame = rented.AsMemory(0, address.FrameLength);
            await ReadExactlyAsync(handle, frame, address.Offset, path, cancellationToken).ConfigureAwait(false);
            return ReadValidatedPayload(expectedKey, address, frame.Span, path, request);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: false);
        }
    }

    public ValueTask<IReadOnlyList<SegmentCoreRecord>> ReadManyAsync(
        IReadOnlyList<KeyValuePair<string, StripedObjectLogRecordAddress>> locators,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(locators);
        var ordered = new PhysicalRead[locators.Count];
        for (var i = 0; i < ordered.Length; i++) ordered[i] = new(locators[i].Key, locators[i].Value);
        return ReadOwnedAsync(ordered, ordered.Length, cancellationToken);
    }

    // The caller transfers this snapshot. Sorting it in place avoids copying every
    // locator again. The unused tail consists of keys missing at capture time.
    internal async ValueTask<IReadOnlyList<SegmentCoreRecord>> ReadOwnedAsync(
        PhysicalRead[] ordered, int count, CancellationToken cancellationToken,
        ISegmentWindowReader? windowReader = null, int[]? outputOrder = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (count == 0) return [];
        var reader = windowReader ?? _options.PhysicalReader;
        static int Compare(PhysicalRead left, PhysicalRead right)
        {
            var stripe = left.Locator.Stripe.CompareTo(right.Locator.Stripe);
            if (stripe != 0) return stripe;
            var segment = left.Locator.Address.SegmentId.CompareTo(right.Locator.Address.SegmentId);
            return segment != 0 ? segment : left.Locator.Address.Offset.CompareTo(right.Locator.Address.Offset);
        }
        // Preserve physical locality. Only complete journal reads carry a
        // permutation, so ordinary scans keep their physical result order.
        if (outputOrder is null) ordered.AsSpan(0, count).Sort(Compare);
        else ordered.AsSpan(0, count).Sort(outputOrder.AsSpan(0, count), Compare);
        var results = new SegmentCoreRecord[count];
        // Spread long spans across bounded workers. Each worker still applies the
        // configured window and gap limits and validates each selected frame.
        var bound = BulkReadWindow.WorkerSpan(_options.MaximumReadWindowBytes);
        var groups = new List<(int Start, int End)>();
        for (var start = 0; start < count;)
        {
            var end = start + 1;
            var first = ordered[start].Locator;
            cancellationToken.ThrowIfCancellationRequested();
            while (end < count && ordered[end].Locator.Stripe == first.Stripe
                && ordered[end].Locator.Address.SegmentId == first.Address.SegmentId)
            {
                var address = ordered[end].Locator.Address;
                if (address.Offset - first.Address.Offset > bound - address.FrameLength) break;
                end++;
            }
            groups.Add((start, end));
            start = end;
        }
        await Parallel.ForEachAsync(
            groups,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Min(
                    _options.MaximumParallelReads,
                    Math.Max(1, Environment.ProcessorCount))
            },
            async (group, token) =>
            {
                var locator = ordered[group.Start].Locator;
                // Already on a bounded worker. Use the point-read handle only for small
                // frames in a single bounded span. Leave larger or sparse I/O asynchronous.
                var last = ordered[group.End - 1].Locator.Address;
                var span = last.Offset - locator.Address.Offset;
                var length = group.End - group.Start;
                var synchronous = _options.SynchronousPointReadMaximumBytes > 0 && length <= 4096
                    && span <= bound - last.FrameLength;
                for (var i = group.Start; synchronous && i < group.End; i++)
                    synchronous = ordered[i].Locator.Address.FrameLength <= _options.SynchronousPointReadMaximumBytes;
                var gap = BulkReadWindow.MaximumGap(_options.MaximumReadGapBytes, synchronous, span, length);
                using var segment = await AcquireAsync(new(locator.Stripe, locator.Address.SegmentId, !synchronous),
                    token, independent: synchronous && length >= 32).ConfigureAwait(false);
                var path = segment.Path;
                var handle = segment.Handle;
                var cursor = group.Start;
                while (cursor < group.End)
                {
                    token.ThrowIfCancellationRequested();
                    var first = ordered[cursor];
                    ValidateLocator(first.Key, first.Locator);
                    var windowStart = first.Locator.Address.Offset;
                    var windowEnd = checked(windowStart + first.Locator.Address.FrameLength);
                    var end = cursor + 1;
                    while (end < group.End)
                    {
                        var candidate = ordered[end];
                        ValidateLocator(candidate.Key, candidate.Locator);
                        var candidateStart = candidate.Locator.Address.Offset;
                        if (!BulkReadWindow.TryExtend(windowStart, ref windowEnd, candidateStart,
                                candidate.Locator.Address.FrameLength, gap, _options.MaximumReadWindowBytes))
                            break;
                        end++;
                    }

                    var windowLength = checked((int)(windowEnd - windowStart));
                    var rented = ArrayPool<byte>.Shared.Rent(windowLength);
                    try
                    {
                        var window = rented.AsMemory(0, windowLength);
                        var filled = synchronous
                            ? reader.Read(handle, window.Span, windowStart, token)
                            : await reader.ReadAsync(handle, window, windowStart, token)
                                .ConfigureAwait(false);
                        if (filled != windowLength)
                            throw new ObjectLogCorruptionException(
                                $"Unexpected end of segment '{path}' at offset {windowStart + filled:N0}.");
                        for (var index = cursor; index < end; index++)
                        {
                            token.ThrowIfCancellationRequested();
                            var item = ordered[index];
                            var address = item.Locator.Address;
                            var relativeOffset = checked((int)(address.Offset - windowStart));
                            var frame = window.Span.Slice(relativeOffset, address.FrameLength);
                            results[outputOrder is null ? index : outputOrder[index]] = new SegmentCoreRecord(
                                item.Key,
                                ReadValidatedPayload(item.Key, address, frame, path));
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented, clearArray: false);
                    }

                    cursor = end;
                }
            }).ConfigureAwait(false);
        return results;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_handles)
        {
            while (_idle.First is not null) EvictOldest();
            // Active leases retire their own handle on release.
        }
    }

    private async ValueTask<Lease> AcquireAsync(SegmentKey key, CancellationToken token, bool independent = false)
    {
        await _slots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_handles)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                // Overlapping synchronous reads on the same Windows handle can
                // serialize. Prefer an idle handle for a second bulk worker, still
                // subject to the single slot limit shared with point and async reads.
                if (independent && OperatingSystem.IsWindows())
                {
                    var lanes = Math.Min(Math.Min(8, _options.MaximumParallelReads), _options.MaximumOpenReadHandles);
                    while (key.Lane + 1 < lanes && _handles.TryGetValue(key, out var active) && active.Users != 0)
                        key = key with { Lane = key.Lane + 1 };
                }
                if (!_handles.TryGetValue(key, out var entry))
                {
                    // A slot guarantees that at least one handle is idle when at capacity.
                    if (_handles.Count == _options.MaximumOpenReadHandles) EvictOldest();
                    var flags = FileOptions.RandomAccess | (key.Async ? FileOptions.Asynchronous : FileOptions.None);
                    entry = new Entry(key, OpenSegment(_rootDirectory, key, flags));
                    _handles.Add(key, entry);
                }
                else if (entry.Users == 0) _idle.Remove(entry.Node);
                entry.Users++;
                return new Lease(this, entry);
            }
        }
        catch { _slots.Release(); throw; }
    }

    private void EvictOldest()
    {
        var entry = _idle.First!.Value;
        _idle.RemoveFirst();
        _handles.Remove(entry.Key);
        entry.Segment.Handle.Dispose();
    }

    private void Release(Entry entry)
    {
        lock (_handles)
        {
            if (--entry.Users == 0)
            {
                _idle.AddLast(entry.Node);
                if (_disposed != 0) EvictOldest();
            }
        }
        _slots.Release();
    }

    private sealed class Entry
    {
        internal Entry(SegmentKey key, SegmentReadHandle segment)
        {
            Key = key;
            Segment = segment;
            Node = new(this);
        }

        internal readonly SegmentKey Key;
        internal readonly SegmentReadHandle Segment;
        internal readonly LinkedListNode<Entry> Node;
        internal int Users;
    }

    private readonly struct Lease(ObjectLogRecordReader owner, Entry entry) : IDisposable
    {
        public SafeFileHandle Handle => entry.Segment.Handle;
        public string Path => entry.Segment.Path;
        public void Dispose() => owner.Release(entry);
    }

    private static SegmentReadHandle OpenSegment(string rootDirectory, SegmentKey key, FileOptions options)
    {
        var path = SegmentCoreIndependentFiles.Resolve(rootDirectory, key.Stripe, key.SegmentId);
        return new SegmentReadHandle(
            path,
            File.OpenHandle(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                options));
    }

    private static void ValidateLocator(string expectedKey, StripedObjectLogRecordAddress locator)
    {
        var address = locator.Address;
        if (locator.Stripe < 0
            || address.SegmentId is 0 or long.MinValue
            || address.Offset < ObjectLogFormat.SegmentHeaderSize
            || address.FrameLength < ObjectLogFormat.FrameHeaderSize + ObjectLogFormat.FrameFooterSize
            || address.FrameLength > ObjectLogFormat.MaximumFrameBytes)
        {
            throw new ObjectLogCorruptionException($"Primary index contains an invalid locator for '{expectedKey}'.");
        }
    }

    private static byte[] ReadValidatedPayload(
        string expectedKey,
        ObjectLogRecordAddress address,
        ReadOnlySpan<byte> frame,
        string path,
        RecordPayloadRead request = default)
    {
        var header = ObjectLogFormat.ParseFrameHeader(
            frame[..ObjectLogFormat.FrameHeaderSize],
            path,
            address.Offset);
        ObjectLogFormat.ValidateFrame(frame, header, path, address.Offset);
        if (header.Kind != ObjectLogRecordKind.Put
            || header.Lsn != address.Lsn
            || header.FrameLength != address.FrameLength
            || !ObjectLogFormat.KeyEquals(frame, header, expectedKey))
        {
            throw new ObjectLogCorruptionException(
                $"Primary-index locator for '{expectedKey}' points to a different object-log record.");
        }

        // A match only avoids allocation. Never bypass frame, locator, LSN or key validation.
        return ObjectLogFormat.ReadPayload(frame, header, request);
    }

    private async ValueTask ReadExactlyAsync(
        SafeFileHandle handle,
        Memory<byte> destination,
        long offset,
        string path,
        CancellationToken cancellationToken)
    {
        var filled = await _options.PhysicalReader.ReadAsync(handle, destination, offset, cancellationToken).ConfigureAwait(false);
        if (filled != destination.Length)
            throw new ObjectLogCorruptionException(
                $"Unexpected end of segment '{path}' at offset {offset + filled:N0}.");
    }

    private void ReadExactly(
        SafeFileHandle handle,
        Span<byte> destination,
        long offset,
        string path,
        CancellationToken cancellationToken)
    {
        var filled = _options.PhysicalReader.Read(handle, destination, offset, cancellationToken);
        if (filled != destination.Length)
            throw new ObjectLogCorruptionException(
                $"Unexpected end of segment '{path}' at offset {offset + filled:N0}.");
    }

    private readonly record struct SegmentKey(int Stripe, long SegmentId, bool Async, int Lane = 0);

    private sealed record SegmentReadHandle(string Path, SafeFileHandle Handle);
}
