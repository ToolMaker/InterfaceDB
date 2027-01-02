// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;

namespace InterfaceDB.Repositories.Adapters.Memory;

internal sealed partial class MemoryRepository<T>
{
    private readonly record struct Candidate(T Input, IObjectEnvelope<T> Envelope, MemoryChange<T>? Change,
        int PreviousBytes, PreparedIndexMutation IndexMutation = default);

    public async ValueTask<T> WriteAsync(T contractInstance, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contractInstance);
        return (await SaveAsync(null, contractInstance, cancellationToken).ConfigureAwait(false))[0];
    }

    public ValueTask<IReadOnlyList<T>> WriteManyAsync(IEnumerable<T> contractInstances,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contractInstances);
        return SaveAsync(contractInstances as IReadOnlyList<T> ?? contractInstances.ToArray(), null, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<T>> SaveAsync(IReadOnlyList<T>? values, T? single, CancellationToken token)
    {
        _delivery.Guard();
        await InitializeAsync(token).ConfigureAwait(false);
        int count = values?.Count ?? 1;
        if (count == 0) return [];
        if (count > _options.MaximumRecords)
            throw new MemoryRepositoryLimitException(nameof(_options.MaximumRecords));
        // The common single save needs no staging array.
        Candidate first = default;
        var staged = count == 1 ? null : new Candidate[count];
        var results = new T[count];
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var catalog = Catalog;
            _delivery.Check();
            // Backing stores can retain the array. The resident store consumes a single
            // change synchronously and needs no owned array for memory-only writes.
            var batch = count == 1 && Mode == MemoryWriteMode.MemoryOnly ? null : new MemoryChange<T>[count];
            var instances = count > 1 ? new HashSet<T>(count, ReferenceEqualityComparer.Instance) : null;
            var reserved = count > 1 ? new HashSet<string>(count, StringComparer.Ordinal) : null;
            var suffixes = count > 1 && _identity.ObjectCardinality == StorageObjectCardinality.Multiple
                ? new Dictionary<string, int>(StringComparer.Ordinal) : null;
            int changed = 0;
            var coordinator = _publication.Coordinator;
            List<PlacementMutation<T>>? mutations = null;
            int added = 0;
            long delta = 0;
            long stagedBytes = 0;
            long pendingBytes = 0;
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var value = values is null ? single : values[i];
                ArgumentNullException.ThrowIfNull(value);
                if (instances?.Add(value) == false) throw new ArgumentException("A memory batch cannot repeat an object.");
                var item = await StageAsync(value, catalog, reserved, suffixes, token).ConfigureAwait(false);
                if (staged is null) first = item;
                else staged[i] = item;
                if (item.Change is not { } change) continue;
                // Distinct physical keys all survive the batch. Bound staging itself before
                // materializing any more records, then check the net change against live state.
                stagedBytes += change.Record!.Snapshot.ByteLength;
                if (stagedBytes > _options.MaximumBytes)
                    throw new MemoryRepositoryLimitException(nameof(_options.MaximumBytes));
                if (Mode == MemoryWriteMode.WriteBehind)
                {
                    if (changed >= _options.MaximumPendingChanges)
                        throw new MemoryRepositoryLimitException(nameof(_options.MaximumPendingChanges));
                    pendingBytes += change.PendingBytes;
                    if (pendingBytes > _options.MaximumPendingBytes)
                        throw new MemoryRepositoryLimitException(nameof(_options.MaximumPendingBytes));
                }
                delta += change.Record.Snapshot.ByteLength - item.PreviousBytes;
                if (change.PreviousRevision is null) added++;
                if (batch is not null) batch[changed] = change;
                changed++;
                if (coordinator is { RequiresRows: true })
                    (mutations ??= []).Add(new(change.Record.Key, item.Envelope.RevisionTimestampUtcMicroseconds, item.Envelope.ObjectInstance));
            }
            catalog.CheckCapacity(added, delta);
            token.ThrowIfCancellationRequested();
            if (changed == 0)
            {
                for (int i = 0; i < count; i++)
                {
                    var item = staged is null ? first : staged[i];
                    results[i] = _revisions.Publish(item.Input, item.Envelope, cacheRevision: false);
                }
                return results;
            }
            if (changed != count) Array.Resize(ref batch, changed);
            using var decision = coordinator is null ? null :
                await coordinator.PrepareAsync(mutations, token).ConfigureAwait(false);
            var delivery = batch is null ? null : await _delivery.AcceptAsync(batch, pendingBytes, standalone: values is null).ConfigureAwait(false);
            try
            {
                using var changing = _generation.BeginChange();
                var publication = _publication.Begin(publishing: true);
                try
                {
                    if (batch is null) catalog.ApplyOne(first.Change!);
                    else catalog.Apply(batch);
                    for (int i = 0; i < count; i++)
                    {
                        var item = staged is null ? first : staged[i];
                        var saved = results[i] = _revisions.Publish(item.Input, item.Envelope, cacheRevision: false);
                        if (item.Change is not { Record: { } row }) continue;
                        CommittedWriteCapture<T>.Remember(item.Envelope, row.Snapshot);
                        publication.Record(row.Key, saved, EnvelopeCommitOrder.Get(item.Envelope), prepared: item.IndexMutation);
                    }
                    publication.Complete();
                }
                finally { publication.Dispose(); }
                changing.Complete();
                decision?.Commit();
            }
            catch (Exception error)
            {
                _publicationFailure = error;
                throw;
            }
            // The accepted immutable work must always reach the drain barrier, including
            // when a custom contract setter throws during publication.
            finally { _delivery.Published(delivery); }
        }
        finally { _writer.Release(); }

        // Application and storage observers cannot veto a commit or hold the writer gate.
        if (_policy.RaiseNotifications)
        {
            for (int i = 0; i < count; i++)
            {
                var item = staged is null ? first : staged[i];
                if (item.Change is not { Record: { } row } change) continue;
                await _events.PublishSnapshotAsync(ContractEvent.Stored, row.Snapshot, deleted: false).ConfigureAwait(false);
                if (change.PreviousRevision is null)
                    await _events.PublishSnapshotAsync(ContractEvent.Added, row.Snapshot, deleted: false).ConfigureAwait(false);
            }
        }
        return results;
    }

    private async ValueTask<Candidate> StageAsync(T input, MemoryCatalog<T> catalog, HashSet<string>? reserved,
        Dictionary<string, int>? suffixes, CancellationToken token)
    {
        if (input.Envelope is { State: StorageObjectState.Deleted } removed)
            throw new StorageObjectDeletedException(removed.EnvelopeCacheKey, removed.Location);
        StoredContractEnvelopeAccessor<T>.ValidateType(input);
        var key = input.Envelope?.EnvelopeCacheKey;
        var fresh = string.IsNullOrWhiteSpace(key);
        string? location = null;
        if (!fresh && !EnvelopeWriteCoordinator<T>.ExpectsMissing(input.Envelope!))
        {
            location = input.Envelope!.Location;
            if (!_codec.OwnsLocation(location, key!))
                throw new InvalidOperationException("The update must use a record issued by this memory repository.");
        }

        var staging = _lifecycle as IStagedEnvelopeLifecycle<T>
            ?? throw new NotSupportedException("Memory writes require staged envelope support.");
        var candidate = staging.Stage(input);
        if (fresh)
        {
            key = candidate.EnvelopeCacheKey;
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            if (_identity.ObjectCardinality == StorageObjectCardinality.Multiple)
                key = catalog.Allocate(key, suffixes, reserved);
        }
        if (reserved?.Add(key!) == false) throw new ArgumentException("A memory batch cannot repeat a physical key.");
        candidate.EnvelopeCacheKey = key!;
        location ??= _codec.Location(key!);
        candidate.Location = location;
        candidate.State = StorageObjectState.Active;
        staging.Seal(candidate);
        candidate.ImplementationTypeName = candidate.ObjectInstance!.GetType().AssemblyQualifiedName;
        var current = catalog.Find(key!);
        IObjectEnvelope<T> prepared;
        byte[]? payload = null;
        if (_policy.SkipUnchangedSaves && current?.Snapshot is IEncodedSnapshot committed &&
            _revisions.TryPrepareComparison(candidate, fresh, current.Revision, token))
        {
            payload = _codec.Serialize(candidate);
            prepared = _revisions.CompleteComparison(candidate, committed.Encoded, ref payload, token);
        }
        else
            prepared = await _revisions.PrepareWithLookupAsync(candidate, fresh, current?.Revision,
                _readCurrent, token).ConfigureAwait(false);
        if (EnvelopeWriteOutcome.IsNoChange(prepared)) return new(input, prepared, null, 0);
        var record = _codec.Encode(prepared, location, payload);
        var mutation = _lifecycle is IPlainEnvelopeLifecycle { SupportsDirectValues: true }
            ? _publication.Prepare(record.Key, prepared.ObjectInstance, null, token) : default;
        return new(input, prepared, new(record.Key, current?.Revision, record,
            EnvelopeWriteCoordinator<T>.IsMetadataOnly(candidate) ? current!.Snapshot : null,
            EnvelopeWriteCoordinator<T>.IsQuietImport(candidate)), current?.ByteLength ?? 0, mutation);
    }

    private ValueTask<T?> ReadCurrentAsync(string key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Catalog.Find(key)?.Read(cache: false));
    }

    public async ValueTask<bool> DeleteAsync(T contractInstance, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contractInstance);
        _delivery.Guard();
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var envelope = contractInstance.Envelope ?? throw new StorageObjectNotPersistedException(typeof(T));
        if (envelope.State == StorageObjectState.Deleted) return false;
        var key = envelope.EnvelopeCacheKey;
        if (!_codec.OwnsLocation(envelope.Location, key))
            throw new InvalidOperationException("The delete must use a record issued by this memory repository.");
        MemoryRecord<T>? current;
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var catalog = Catalog;
            _delivery.Check();
            current = catalog.Find(key);
            await _revisions.PrepareWithLookupAsync(envelope, false, current?.Revision,
                _readCurrent, cancellationToken, deleting: true).ConfigureAwait(false);
            if (current is null) return false;
            cancellationToken.ThrowIfCancellationRequested();
            var deletion = new MemoryChange<T>(key, current.Revision, null);
            var mutation = _publication.Prepare(key, null, null, cancellationToken);
            using var decision = _publication.Coordinator is not { } coordinator ? null :
                await coordinator.PrepareAsync(new PlacementMutation<T>(key, 0, null), cancellationToken).ConfigureAwait(false);
            var delivery = Mode == MemoryWriteMode.MemoryOnly ? null :
                await _delivery.AcceptAsync([deletion], deletion.PendingBytes).ConfigureAwait(false);
            try
            {
                using var changing = _generation.BeginChange();
                var publication = _publication.Begin(publishing: true);
                try
                {
                    catalog.ApplyOne(deletion);
                    EnvelopeCommitOrder.Stamp(envelope);
                    envelope.State = StorageObjectState.Deleted;
                    publication.Record(key, null, EnvelopeCommitOrder.Get(envelope), prepared: mutation);
                    publication.Complete();
                }
                finally { publication.Dispose(); }
                changing.Complete();
                decision?.Commit();
            }
            catch (Exception error)
            {
                _publicationFailure = error;
                throw;
            }
            finally { _delivery.Published(delivery); }
        }
        finally { _writer.Release(); }
        if (_policy.RaiseNotifications)
            await _events.PublishSnapshotAsync(ContractEvent.Deleted, current.Snapshot, deleted: true).ConfigureAwait(false);
        return true;
    }

    public IContractSubscription SubscribeToAdded(Func<IObjectEnvelope<T>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null)
        => _events.Subscribe(ContractEvent.Added, handler, keepAlive);
    public IContractSubscription SubscribeToRemoved(Func<IObjectEnvelope<T>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null)
        => _events.Subscribe(ContractEvent.Removed, handler, keepAlive);
    public IContractSubscription SubscribeToStored(Func<IObjectEnvelope<T>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null)
        => _events.Subscribe(ContractEvent.Stored, handler, keepAlive);
    public IContractSubscription SubscribeToDeleted(Func<IObjectEnvelope<T>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null)
        => _events.Subscribe(ContractEvent.Deleted, handler, keepAlive);
    public ValueTask ContractAdded(IObjectEnvelope<T> value, CancellationToken cancellationToken = default)
        => _events.PublishAsync(ContractEvent.Added, value, cancellationToken);
    public ValueTask ContractRemoved(IObjectEnvelope<T> value, CancellationToken cancellationToken = default)
        => _events.PublishAsync(ContractEvent.Removed, value, cancellationToken);
    public ValueTask ContractStored(IObjectEnvelope<T> value, CancellationToken cancellationToken = default)
        => _events.PublishAsync(ContractEvent.Stored, value, cancellationToken);
    public ValueTask ContractDeleted(IObjectEnvelope<T> value, CancellationToken cancellationToken = default)
        => _events.PublishAsync(ContractEvent.Deleted, value, cancellationToken);
}
