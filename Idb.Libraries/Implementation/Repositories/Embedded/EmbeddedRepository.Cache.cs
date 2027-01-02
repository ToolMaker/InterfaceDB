// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Adapters.Embedded;

internal sealed partial class EmbeddedRepository<TContract, TRecord> where TContract : class, IStoredContract<TContract>
{
    private const int CacheMutationGateCount = 64;
    private readonly object[] _cacheMutationGates = CreateCacheMutationGates();

    public IEnumerable<KeyValuePair<string, TContract>> EnumerateCachedObjects()
    {
        _protection?.ThrowIfFaulted();
        return CachedEnvelopeEnumeration.Enumerate(_envelopes)
            .Select(item => new KeyValuePair<string, TContract>(item.Key,
                CommittedCacheCopies<TContract>.Copy(item.Value.Envelope!, pinnedInstance: item.Value).ObjectInstance!));
    }

    internal async Task HydrateAsync()
    {
        var hydrationCandidates = CaptureHydrationCandidates();
        if (hydrationCandidates.Count == 0)
        {
            return;
        }

        var records = await ReadManyCurrentAsync(hydrationCandidates.Keys.ToArray(), CancellationToken.None).ConfigureAwait(false);
        await Parallel.ForEachAsync(
            records,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(_storagePolicy.MaxConcurrency, 1, 256)
            },
            async (item, cancellationToken) =>
            {
                var record = _unpack(item);
                cancellationToken.ThrowIfCancellationRequested();
                if (hydrationCandidates.TryGetValue(record.Key, out var expectedCacheEntry)
                    && IsCurrentCacheEntry(record.Key, expectedCacheEntry))
                {
                    await MaterializeAndCacheIfUnchangedAsync(
                        record.Key,
                        record.Payload,
                        expectedCacheEntry,
                        cancellationToken).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
    }

    private void CacheReadIfUnchanged(
        string key,
        IObjectEnvelope<TContract> envelope,
        TContract instance,
        byte[] payload, IObjectEnvelope<TContract>? expectedCacheEntry, bool takeOwnership = false)
    {
        // An unchanged metadata-only entry needs no publication. If another writer
        // replaced or removed it, the correct action is also to leave the cache alone.
        if (expectedCacheEntry is null
            || StorageObjectCachePolicy.CanReuseMetadata(expectedCacheEntry, envelope, instance, _storagePolicy))
            return;

        lock (GetCacheMutationGate(key))
        {
            if (!_envelopes.TryGetValue(key, out var current) || !ReferenceEquals(current, expectedCacheEntry))
                return;

            var cached = CreateCachedEnvelope(envelope, instance, takeOwnership);
            RememberPayloadHint(cached, payload);
            _envelopes.AddOrUpdate(key, ToLogicalKey(key), cached);
        }

        ObservePhysicalKey(key);
    }

    private void RemoveCachedEnvelopeIfUnchanged(string key, IObjectEnvelope<TContract>? expected)
    {
        lock (GetCacheMutationGate(key))
        {
            if (expected is not null && _envelopes.TryGetValue(key, out var current)
                && ReferenceEquals(current, expected))
            {
                _envelopes.Remove(key);
            }
        }
    }

    internal void CacheEnvelopeSkeleton(string physicalKey)
    {
        var envelope = _envelopeFactory();
        envelope.EnvelopeCacheKey = physicalKey;
        envelope.VersionTag = string.IsNullOrWhiteSpace(_contractConfig.ActiveVersion)
            ? "1.0.0"
            : _contractConfig.ActiveVersion;
        envelope.Location = physicalKey;
        envelope.ObjectInstance = null;
        envelope.ObjectInstanceWeakReference = null;
        envelope.State = StorageObjectState.Active;
        lock (GetCacheMutationGate(physicalKey))
        {
            _envelopes.AddOrUpdate(physicalKey, ToLogicalKey(physicalKey), envelope);
        }

        ObservePhysicalKey(physicalKey);
    }

    private void RememberPayloadHint(IObjectEnvelope<TContract> cached, byte[] payload)
    {
        if (_storagePolicy.SkipUnchangedSaves && _protection is null &&
            _serializer is IDeferredEnvelopeRevision && cached is IEnvelopeCacheState<TContract> state)
            state.PayloadChangeHint = PayloadChangeHint.Create(payload);
    }

    // Called with the key's writer guard held after the revision check. Only
    // consult this registration's committed cache, never the caller's draft.
    private bool KnownDifferent(string key, long revision, byte[] proposed)
        => _envelopes.TryGetValue(key, out var cached) &&
            cached is IEnvelopeCacheState<TContract> { PayloadChangeHint: not 0 } state &&
            cached.RevisionTimestampUtcMicroseconds == revision && cached.EnvelopeCacheKey == key &&
            state.PayloadChangeHint != PayloadChangeHint.Create(proposed);

    private void CacheEnvelope(IObjectEnvelope<TContract> hydrated, TContract instance, byte[] payload)
    {
        var cached = CreateCachedEnvelope(hydrated, instance);
        RememberPayloadHint(cached, payload);
        lock (GetCacheMutationGate(cached.EnvelopeCacheKey))
        {
            _envelopes.AddOrUpdate(
                cached.EnvelopeCacheKey,
                ToLogicalKey(cached.EnvelopeCacheKey),
                cached);
        }

        ObservePhysicalKey(cached.EnvelopeCacheKey);
    }

    private IObjectEnvelope<TContract> CreateCachedEnvelope(
        IObjectEnvelope<TContract> hydrated,
        TContract instance, bool takeOwnership = false)
    {
        var caller = instance;
        if (!takeOwnership && StorageObjectCachePolicy.ResolveObjectCacheMode(instance, _storagePolicy) != StorageObjectCacheMode.MetadataOnly)
        {
            hydrated = CommittedCacheCopies<TContract>.Copy(hydrated, retainCache: false);
            instance = hydrated.ObjectInstance!;
            CommittedCacheCopies<TContract>.KeepAlive(caller, instance);
        }
        IObjectEnvelope<TContract> cached;
        if (StorageObjectCachePolicy.ResolveObjectCacheMode(instance, _storagePolicy)
            == StorageObjectCacheMode.StrongObject)
        {
            cached = hydrated;
            StorageObjectCachePolicy.StoreObjectReference(cached, instance, _storagePolicy);
        }
        else
        {
            cached = _envelopeFactory();
            cached.EnvelopeCacheKey = hydrated.EnvelopeCacheKey;
            cached.VersionTag = hydrated.VersionTag;
            cached.Location = hydrated.Location;
            cached.ImplementationTypeName = hydrated.ImplementationTypeName;
            cached.CacheObjectInstance = hydrated.CacheObjectInstance;
            // Both built-in envelopes defer their empty map. Preserve that
            // state without allocating a source dictionary and a copy.
            if (hydrated is not IEncryptedFieldPresence { HasEncryptedFieldValues: false } ||
                cached is not IEncryptedFieldPresence { HasEncryptedFieldValues: false })
                cached.EncryptedFields = StorageFieldMap.Copy(hydrated.EncryptedFields);
            cached.ExtensionMetadata = hydrated.ExtensionMetadata?.ToArray();
            cached.RevisionTimestampUtcMicroseconds = hydrated.RevisionTimestampUtcMicroseconds;
            cached.State = hydrated.State;
            StorageObjectCachePolicy.StoreObjectReference(cached, instance, _storagePolicy);
        }

        return cached;
    }

    private Dictionary<string, IObjectEnvelope<TContract>> CaptureHydrationCandidates()
    {
        var candidates = new Dictionary<string, IObjectEnvelope<TContract>>(StringComparer.Ordinal);
        foreach (var pair in _envelopes)
        {
            lock (GetCacheMutationGate(pair.Key))
            {
                if (_envelopes.TryGetValue(pair.Key, out var current)
                    && ReferenceEquals(current, pair.Value)
                    && !StorageObjectCachePolicy.TryGetObjectInstance(current, out _))
                {
                    candidates.Add(pair.Key, current);
                }
            }
        }

        return candidates;
    }

    private bool IsCurrentCacheEntry(string key, IObjectEnvelope<TContract> expected)
    {
        lock (GetCacheMutationGate(key))
        {
            return _envelopes.TryGetValue(key, out var current)
                && ReferenceEquals(current, expected);
        }
    }

    private void RemoveCachedEnvelope(string key)
    {
        lock (GetCacheMutationGate(key))
        {
            _envelopes.Remove(key);
        }
    }

    private object GetCacheMutationGate(string key)
    {
        var hashCode = StringComparer.Ordinal.GetHashCode(key);
        return _cacheMutationGates[(int)((uint)hashCode % CacheMutationGateCount)];
    }

    private static object[] CreateCacheMutationGates()
    {
        var gates = new object[CacheMutationGateCount];
        for (var index = 0; index < gates.Length; index++)
        {
            gates[index] = new object();
        }

        return gates;
    }
}
