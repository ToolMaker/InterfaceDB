// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Adapters.Embedded;

internal sealed partial class EmbeddedRepository<TContract, TRecord> where TContract : class, IStoredContract<TContract>
{
    internal IAsyncEnumerable<InitialIndexRow<TContract>>? TryInitializeIndex(CancellationToken token) =>
        _indexReader is not null && _contractConfig.ActiveVersion is { Length: > 0 } version
            ? ScanIndexAsync(_indexReader, version, token) : null;

    private async IAsyncEnumerable<InitialIndexRow<TContract>> ScanIndexAsync(IScalarEnvelopeIndexReader reader,
        string version, [EnumeratorCancellation] CancellationToken token)
    {
        await EnsureInitializedAsync(hydrateOnInitialize: false, token).ConfigureAwait(false);
        // Pin cache entry identities before capturing storage membership. A concurrent
        // commit replaces the entry and is replayed by the index manager at handover.
        var expected = _envelopes.Values.ToDictionary(static e => e.EnvelopeCacheKey, StringComparer.Ordinal);
        var parallel = _serializer is IParallelEnvelopeDecoder { SupportsParallelReads: true } &&
            !expected.Values.Any(static entry => StorageObjectCachePolicy.TryGetObjectInstance(entry, out _));
        await foreach (var row in _batchReader.ScanOrderedAsync(Store.StreamBatchesAsync(token),
            ReadIndexRow, parallel, token).ConfigureAwait(false))
            yield return row;

        async ValueTask<InitialIndexRow<TContract>> ReadIndexRow(TRecord record, CancellationToken ct)
        {
            var (key, payload) = _unpack(record);
            expected.TryGetValue(key, out var prior);
            ValidateStoredPayload(payload, "Stored payload");
            if (reader.TryReadIndex(payload, key, version, out var row))
            {
                if (!typeof(TContract).IsAssignableFrom(row.Implementation) || row.Values?.Length != _contractIndexCount ||
                    row.Revision < 0)
                    throw new InvalidDataException("The projected row does not match the registered index schema.");
                if (!row.CacheObjectInstance && !StorageObjectCachePolicy.HasCacheAttribute(row.Implementation) &&
                    SearchIndexDiscovery.Discover(row.Implementation).Count == 0)
                {
                    _revisions.ObserveCommittedRevision(key, row.Revision);
                    CacheIndexMetadata(key, version, row, payload, prior);
                    return new(key, row.Implementation, null, row.Values);
                }
            }

            // Preserve ordinary decryption, migrations, custom implementation indexes
            // and caching semantics when even one row cannot be projected.
            var envelope = await MaterializeAndCacheAsync(key, payload, prior, ct).ConfigureAwait(false);
            var value = envelope.ObjectInstance ?? throw new InvalidDataException("The stored record has no entity.");
            return new(key, ContractInstance<TContract>.Implementation(value).GetType(), value, null);
        }
    }

    private void CacheIndexMetadata(string key, string version, ScalarEnvelopeIndexRow row, byte[] payload,
        IObjectEnvelope<TContract>? previous)
    {
        if (previous is null) return;
        var name = row.ImplementationTypeName ?? row.Implementation.AssemblyQualifiedName;
        lock (GetCacheMutationGate(key))
        {
            if (!_envelopes.TryGetValue(key, out var current) || !ReferenceEquals(previous, current)) return;
            var cached = _envelopeFactory();
            cached.EnvelopeCacheKey = key;
            cached.VersionTag = version;
            cached.Location = key;
            cached.ImplementationTypeName = name;
            cached.CacheObjectInstance = false;
            cached.State = StorageObjectState.Active;
            cached.RevisionTimestampUtcMicroseconds = row.Revision;
            RememberPayloadHint(cached, payload);
            _envelopes.AddOrUpdate(key, ToLogicalKey(key), cached);
        }
        ObservePhysicalKey(key);
    }
}
