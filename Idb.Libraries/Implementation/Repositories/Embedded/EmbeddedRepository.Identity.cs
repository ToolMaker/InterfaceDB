// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;

namespace InterfaceDB.Repositories.Adapters.Embedded;

internal sealed partial class EmbeddedRepository<TContract, TRecord> where TContract : class, IStoredContract<TContract>
{
    private readonly ConcurrentDictionary<string, byte> _reservedKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SuffixAllocator> _suffixAllocators = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _identityGate = new(1, 1);

    private async ValueTask<bool> ResolveAndReserveNewIdentityAsync(
        IObjectEnvelope<TContract> envelope,
        CancellationToken cancellationToken)
    {
        var logicalKey = envelope.EnvelopeCacheKey;
        if (_identityFactory.ObjectCardinality == StorageObjectCardinality.Multiple)
        {
            if (!_suffixAllocators.TryGetValue(logicalKey, out var allocator))
            {
                var firstSuffix = _envelopes.GetGroupCount(logicalKey);
                var firstPhysicalKey = ToPhysicalKey(logicalKey, firstSuffix);
                if (!_envelopes.ContainsKey(firstPhysicalKey)
                    && _reservedKeys.TryAdd(firstPhysicalKey, 0))
                {
                    envelope.EnvelopeCacheKey = firstPhysicalKey;
                    return true;
                }

                if (firstSuffix == int.MaxValue)
                {
                    throw new InvalidOperationException(
                        "The logical storage key has exhausted its physical suffix range.");
                }

                allocator = _suffixAllocators.GetOrAdd(
                    logicalKey,
                    static (_, nextSuffix) => new SuffixAllocator(nextSuffix),
                    firstSuffix + 1);
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var physicalKey = ToPhysicalKey(logicalKey, allocator.ReserveNext());
                if (!_envelopes.ContainsKey(physicalKey) && _reservedKeys.TryAdd(physicalKey, 0))
                {
                    envelope.EnvelopeCacheKey = physicalKey;
                    return true;
                }
            }
        }

        await _identityGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_envelopes.GetGroupCount(logicalKey) != 0
                || !_reservedKeys.TryAdd(logicalKey, 0))
            {
                throw new InvalidOperationException(
                    $"A storage object already exists for single-object key '{logicalKey}'.");
            }

            envelope.EnvelopeCacheKey = logicalKey;
            return true;
        }
        finally
        {
            _identityGate.Release();
        }
    }

    private void ObservePhysicalKey(string physicalKey)
    {
        if (_identityFactory.ObjectCardinality != StorageObjectCardinality.Multiple
            || !TrySplitPhysicalKey(physicalKey, out var logicalKey, out var suffix))
        {
            return;
        }

        var nextSuffix = suffix == int.MaxValue ? int.MaxValue : suffix + 1;
        if (suffix == 0 && !_suffixAllocators.TryGetValue(logicalKey, out _))
        {
            // The one-object-per-logical-key case can derive its next suffix from the group count.
            // Avoid one allocator object and dictionary entry for every default unique identity.
            return;
        }

        var allocator = _suffixAllocators.GetOrAdd(
            logicalKey,
            static (_, firstSuffix) => new SuffixAllocator(firstSuffix),
            nextSuffix);
        allocator.AdvanceToAtLeast(nextSuffix);
    }

    private void ReleaseReservation(PreparedWrite item)
    {
        if (item.Reserved)
        {
            _reservedKeys.TryRemove(item.Envelope.EnvelopeCacheKey, out _);
        }
    }

    private void EnsureInitializedSynchronously() =>
        EnsureInitializedAsync(hydrateOnInitialize: false, CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();

    private static string ToPhysicalKey(string logicalKey, int index) =>
        EnvelopeCacheKey.ToPhysicalKey(logicalKey, index);

    private string ToLogicalKey(string physicalKey)
    {
        return _identityFactory.ObjectCardinality == StorageObjectCardinality.Multiple
            && TrySplitPhysicalKey(physicalKey, out var logicalKey, out _)
            ? logicalKey
            : physicalKey;
    }

    private static bool TrySplitPhysicalKey(string physicalKey, out string logicalKey, out int suffix)
        => EnvelopeCacheKey.TrySplitPhysicalKey(physicalKey, out logicalKey, out suffix);

    private sealed class SuffixAllocator
    {
        private int _nextSuffix;

        public SuffixAllocator(int nextSuffix)
        {
            _nextSuffix = Math.Max(0, nextSuffix);
        }

        public int ReserveNext()
        {
            while (true)
            {
                var current = Volatile.Read(ref _nextSuffix);
                if (current == int.MaxValue)
                {
                    throw new InvalidOperationException(
                        "The logical storage key has exhausted its physical suffix range.");
                }

                if (Interlocked.CompareExchange(ref _nextSuffix, current + 1, current) == current)
                {
                    return current;
                }
            }
        }

        public void AdvanceToAtLeast(int nextSuffix)
        {
            while (true)
            {
                var current = Volatile.Read(ref _nextSuffix);
                if (current >= nextSuffix
                    || Interlocked.CompareExchange(ref _nextSuffix, nextSuffix, current) == current)
                {
                    return;
                }
            }
        }
    }
}
