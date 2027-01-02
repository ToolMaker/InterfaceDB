// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Repositories.Adapters.Embedded;

internal sealed partial class EmbeddedRepository<TContract, TRecord> where TContract : class, IStoredContract<TContract>
{
    public async ValueTask<bool> ExistsPhysicalAsync(string physicalKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalKey);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return _envelopes.ContainsKey(physicalKey);
    }

    public bool Exists(string storageKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        EnsureInitializedSynchronously();
        return _envelopes.TryGetGroup(storageKey, out _)
            || (_envelopes.ContainsKey(storageKey) && _envelopes.TryGetGroup(ToLogicalKey(storageKey), out _));
    }

    public bool TryGet(string storageKey, out IReadOnlyList<IObjectEnvelope<TContract>> envelopes)
    {
        var found = TryGetCachedGroup(storageKey, out var group);
        envelopes = group.Select(e => CommittedCacheCopies<TContract>.Copy(e)).ToArray();
        return found;
    }

    private bool TryGetCachedGroup(string storageKey, out IReadOnlyList<IObjectEnvelope<TContract>> envelopes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        EnsureInitializedSynchronously();
        if (_envelopes.TryGetGroup(storageKey, out envelopes)) return true;
        if (_envelopes.ContainsKey(storageKey))
            return _envelopes.TryGetGroup(ToLogicalKey(storageKey), out envelopes);
        return false;
    }

    public async IAsyncEnumerable<IObjectEnvelope<TContract>> InitializeAndEnumerateAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        await foreach (var envelope in EnumerateInitializedAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return envelope;
        }
    }

    public async IAsyncEnumerable<IObjectEnvelope<TContract>> GetAsync(
        string storageKey,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        if (!TryGetCachedGroup(storageKey, out var group))
        {
            yield break;
        }

        foreach (var envelope in group)
        {
            var hydrated = await GetPhysicalAsync(envelope.EnvelopeCacheKey, cancellationToken).ConfigureAwait(false);
            if (hydrated is not null)
            {
                yield return hydrated;
            }
        }
    }

    public async ValueTask<ICommittedEnvelopeSnapshot<TContract>?> CaptureCommittedAsync(
        IObjectEnvelope<TContract> identity, int maximumBytes, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        var payload = await ReadCurrentAsync(identity.EnvelopeCacheKey, cancellationToken).ConfigureAwait(false);
        if (payload is null) return null;
        ValidateStoredPayload(payload, "Notification snapshot");
        if (payload.Length > maximumBytes)
            throw new InvalidDataException("Notification snapshot exceeds the configured byte limit.");
        return new CommittedEnvelopeSnapshot<TContract>(
            payload,
            _serializer,
            _envelopeLifecycle,
            identity.EnvelopeCacheKey,
            identity.EnvelopeCacheKey,
            CreateSerializerContext(identity.EnvelopeCacheKey));
    }

    public async ValueTask<IObjectEnvelope<TContract>?> GetPhysicalAsync(
        string physicalStorageKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalStorageKey);
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        if (_envelopes.TryGetValue(physicalStorageKey, out var cached)
            && StorageObjectCachePolicy.TryGetObjectInstance(cached, out var instance))
        {
            return CommittedCacheCopies<TContract>.Copy(cached, pinnedInstance: instance);
        }

        var payload = await ReadCurrentAsync(physicalStorageKey, cancellationToken).ConfigureAwait(false);
        if (payload is null)
        {
            RemoveCachedEnvelopeIfUnchanged(physicalStorageKey, cached);
            return null;
        }

        return await MaterializeAndCacheAsync(
            physicalStorageKey,
            payload,
            cached,
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<IObjectEnvelope<TContract>>> GetPhysicalManyAsync(
        IReadOnlyList<string> physicalStorageKeys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(physicalStorageKeys);
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        if (physicalStorageKeys.Count == 0)
        {
            return Array.Empty<IObjectEnvelope<TContract>>();
        }
        return await _batchReader.ReadAsync(physicalStorageKeys, cancellationToken).ConfigureAwait(false);
    }

    private async IAsyncEnumerable<IObjectEnvelope<TContract>> EnumeratePartiallyCachedAsync(
        IReadOnlyList<string> keys,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var start = 0; start < keys.Count;)
        {
            var count = Math.Min(start == 0 ? 1 : 256, keys.Count - start);
            var window = new string[count];
            for (var index = 0; index < count; index++)
            {
                window[index] = keys[start + index];
            }
            var envelopes = await GetPhysicalManyAsync(window, cancellationToken).ConfigureAwait(false);
            foreach (var envelope in envelopes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return envelope;
            }
            start += count;
        }
    }

    internal async IAsyncEnumerable<TContract> ScanForReportAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        await foreach (var entity in _batchReader.ScanForReportAsync(
            Store.StreamBatchesAsync(cancellationToken, _protectedReader is null ? null : ReadManyCurrentAsync),
            cancellationToken).ConfigureAwait(false))
            yield return entity;
    }

    public async IAsyncEnumerable<IObjectEnvelope<TContract>> EnumerateAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        await foreach (var envelope in EnumerateInitializedAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return envelope;
        }
    }

    private async IAsyncEnumerable<IObjectEnvelope<TContract>> EnumerateInitializedAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {

        // A complete cache avoids rereading the object log. Materialize independent caller
        // copies from committed cached bytes for warm scans and index rebuilds.
        var cachedEnvelopes = _envelopes.Values;
        var storeCount = await Store.CountAsync(cancellationToken).ConfigureAwait(false);
        var cacheIsCompleteAndStrong = cachedEnvelopes.Count == storeCount;
        if (cacheIsCompleteAndStrong)
        {
            foreach (var envelope in cachedEnvelopes)
            {
                if (envelope.ObjectInstance is null)
                {
                    cacheIsCompleteAndStrong = false;
                    break;
                }
            }
        }

        if (cacheIsCompleteAndStrong)
        {
            foreach (var envelope in cachedEnvelopes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return CommittedCacheCopies<TContract>.Copy(envelope);
            }

            yield break;
        }

        var cachedCount = cachedEnvelopes.Count(static envelope =>
            StorageObjectCachePolicy.TryGetObjectInstance(envelope, out _));
        if (cachedCount > 0 && cachedCount >= cachedEnvelopes.Count / 2)
        {
            var keys = await Store.GetKeysSnapshotAsync(cancellationToken).ConfigureAwait(false);
            await foreach (var envelope in EnumeratePartiallyCachedAsync(keys, cancellationToken).ConfigureAwait(false))
            {
                yield return envelope;
            }
            yield break;
        }

        // Capture identities before the physical snapshot. A save, acknowledgement or delete
        // replaces/removes its entry; a delayed read must not publish over that newer state.
        var expectedEntries = cachedEnvelopes.ToDictionary(
            static envelope => envelope.EnvelopeCacheKey, StringComparer.Ordinal);
        var allowParallel = cachedCount == 0 && _storagePolicy.ObjectCacheMode == StorageObjectCacheMode.MetadataOnly;
        await foreach (var envelope in _batchReader.ScanAsync(
            Store.StreamBatchesAsync(cancellationToken, _protectedReader is null ? null : ReadManyCurrentAsync), expectedEntries, allowParallel, cancellationToken).ConfigureAwait(false))
        {
            yield return envelope;
        }
    }

    public async IAsyncEnumerable<IObjectEnvelope<TContract>> EnumerateByImplementationTypeAsync<TImplementation>(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
        where TImplementation : class, TContract
    {
        await foreach (var envelope in EnumerateAsync(cancellationToken).ConfigureAwait(false))
        {
            if (StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var instance)
                && ContractInstance<TContract>.Is<TImplementation>(instance))
            {
                yield return envelope;
            }
        }
    }

    private ValueTask<byte[]?> ReadCurrentAsync(string key, CancellationToken token) =>
        _protectedReader is null ? Store.GetAsync(key, token) : _protectedReader.ReadAsync(key, token);

    private ValueTask<IReadOnlyList<TRecord>> ReadManyCurrentAsync(IReadOnlyList<string> keys, CancellationToken token) =>
        _protectedReader is null ? Store.ReadManyAsync(keys, token) : _protectedReader.ReadManyAsync(keys, token);

    private async ValueTask<IObjectEnvelope<TContract>> MaterializeAndCacheAsync(
        string key,
        byte[] payload,
        IObjectEnvelope<TContract>? expectedCacheEntry,
        CancellationToken cancellationToken)
    {
        var (envelope, instance, replacementPayload) = Materialize(key, payload);
        if (replacementPayload is not null)
        {
            await ReplaceEncryptedPayloadIfUnchangedAsync(
                key,
                payload,
                replacementPayload,
                cancellationToken).ConfigureAwait(false);
        }
        CacheReadIfUnchanged(key, envelope, instance, replacementPayload ?? payload, expectedCacheEntry);
        return envelope;
    }

    private async ValueTask MaterializeAndCacheIfUnchangedAsync(
        string key,
        byte[] payload,
        IObjectEnvelope<TContract> expectedCacheEntry,
        CancellationToken cancellationToken)
    {
        var (envelope, instance, replacementPayload) = Materialize(key, payload);
        if (replacementPayload is not null)
        {
            await ReplaceEncryptedPayloadIfUnchangedAsync(
                key,
                payload,
                replacementPayload,
                cancellationToken).ConfigureAwait(false);
        }
        CacheReadIfUnchanged(key, envelope, instance, replacementPayload ?? payload, expectedCacheEntry, takeOwnership: true);
    }

    private (IObjectEnvelope<TContract> Envelope, TContract Instance, byte[]? ReplacementPayload) Materialize(
        string key,
        byte[] payload)
    {
        ValidateStoredPayload(payload, "Stored payload");
        var context = CreateSerializerContext(key);
        var result = ContextualObjectSerialization.ReadEnvelope(_serializer, payload, context, key);
        var envelope = result.Envelope;
        if (!string.Equals(envelope.EnvelopeCacheKey, key, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"{_provider} key '{key}' does not match serialized envelope key '{envelope.EnvelopeCacheKey}'.");
        }

        _revisions.ObserveCommittedRevision(key, envelope.RevisionTimestampUtcMicroseconds);
        envelope.Location = key;
        envelope.State = StorageObjectState.Active;
        var instance = _envelopeLifecycle.Unwrap(envelope);
        envelope.ImplementationTypeName ??= instance.GetType().AssemblyQualifiedName
            ?? instance.GetType().FullName
            ?? instance.GetType().Name;
        CommittedCacheCopies<TContract>.Remember(envelope, result.ReplacementPayload ?? payload,
            _serializer, _envelopeLifecycle, _storagePolicy, context, fromStorage: true, copies: CacheCopies);
        return (envelope, instance, result.ReplacementPayload);
    }

    internal byte[] ValidateStoredPayload(byte[] payload, string description)
    {
        _readWindow.ObserveSize(payload.Length);
        if (payload.Length > _storagePolicy.NormalizedMaximumStoredObjectBytes)
        {
            throw new InvalidDataException(
                $"{description} is {payload.Length} bytes, exceeding the configured " +
                $"{_storagePolicy.NormalizedMaximumStoredObjectBytes}-byte limit.");
        }

        return payload;
    }
}
