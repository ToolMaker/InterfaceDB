using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Repositories.Adapters.Embedded;

internal sealed partial class EmbeddedRepository<TContract, TRecord> where TContract : class, IStoredContract<TContract>
{
    public async ValueTask<TContract> WriteAsync(
        TContract contractInstance,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contractInstance);
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        var item = await PrepareWriteAsync(contractInstance, cancellationToken).ConfigureAwait(false);
        var reservationReleased = false;
        try
        {
            var key = item.Envelope.EnvelopeCacheKey;
            using var writeGuard = await _revisions.AcquireAsync(key, cancellationToken).ConfigureAwait(false);
            var stored = _protection is null ? null : await Store.GetAsync(key, cancellationToken).ConfigureAwait(false);
            var previous = _protection is null ? default :
                await _protection.VerifyAsync(key, stored, cancellationToken).ConfigureAwait(false);
            item = await PreparePayloadAsync(item, stored, cancellationToken).ConfigureAwait(false);
            if (EnvelopeWriteOutcome.IsNoChange(item.Envelope)) return _revisions.Publish(contractInstance, item.Envelope);
            // One durable frame is atomic; explicit batches retain the coordinated transaction path.
            using var publication = LinkedReads?.Begin();
            publication?.Committing();
            try
            {
                await Store.SaveOwnedAsync(key, item.Payload, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (publication is not null && Store.IsAdmissionRejection(error))
            {
                // Admission was refused. The engine independently rejects reads after uncertain commits.
                publication.Complete();
                throw;
            }
            if (_protection is not null)
                await _protection.CommitAsync(previous, item.Payload).ConfigureAwait(false);
            var saved = _revisions.Publish(contractInstance, item.Envelope);
            CommittedWriteCapture<TContract>.Remember(
                item.Envelope,
                item.Payload,
                _serializer,
                _envelopeLifecycle,
                CreateSerializerContext(key), item.IndexValues);
            CacheEnvelope(item.Envelope, saved, item.Payload);
            ReleaseReservation(item);
            reservationReleased = true;
            writeGuard.Dispose();
            publication?.Record(key, saved, EnvelopeCommitOrder.Get(item.Envelope), item.IndexValues);
            publication?.Complete();
            Interlocked.Increment(ref _totalMutations);
            if (_storagePolicy.RaiseNotifications)
            {
                await ContractStored(item.Envelope, CancellationToken.None).ConfigureAwait(false);
                if (item.IsNew) await ContractAdded(item.Envelope, CancellationToken.None).ConfigureAwait(false);
            }
            return saved;
        }
        finally { if (!reservationReleased) ReleaseReservation(item); }
    }

    internal async ValueTask<IReadOnlyList<TContract>> WriteManyAsync(
        IEnumerable<TContract> contractInstances, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contractInstances);
        return await WriteBatchAsync(contractInstances as IReadOnlyList<TContract> ?? contractInstances.ToArray(),
            cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<IReadOnlyList<TContract>> WriteBatchAsync(
        IReadOnlyList<TContract> materialized,
        CancellationToken cancellationToken)
    {
        if (materialized.Count == 0)
        {
            return Array.Empty<TContract>();
        }

        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        var prepared = new List<PreparedWrite>(materialized.Count);
        var batchKeys = new HashSet<string>(StringComparer.Ordinal);
        var releasedReservations = 0;
        try
        {
            foreach (var instance in materialized)
            {
                ArgumentNullException.ThrowIfNull(instance);
                var item = await PrepareWriteAsync(instance, cancellationToken).ConfigureAwait(false);
                prepared.Add(item);
                if (!batchKeys.Add(item.Envelope.EnvelopeCacheKey))
                {
                    throw new InvalidOperationException(
                        $"Atomic {_provider} batch contains duplicate physical key '{item.Envelope.EnvelopeCacheKey}'.");
                }
            }
            using var writeGuard = await _revisions.AcquireAsync(batchKeys, cancellationToken).ConfigureAwait(false);
            List<RecordFingerprintChange>? changes = _protection is null ? null : new(prepared.Count);
            var transactionEntriesLength = 0;
            var committedCount = 0;
            for (var index = 0; index < prepared.Count; index++)
            {
                var item = prepared[index];
                var key = item.Envelope.EnvelopeCacheKey;
                var stored = _protection is null ? null : await Store.GetAsync(key, cancellationToken).ConfigureAwait(false);
                var previous = _protection is null ? default :
                    await _protection.VerifyAsync(key, stored, cancellationToken).ConfigureAwait(false);
                prepared[index] = await PreparePayloadAsync(item, stored, cancellationToken).ConfigureAwait(false);
                if (!EnvelopeWriteOutcome.IsNoChange(prepared[index].Envelope))
                {
                    committedCount++;
                    var payload = prepared[index].Payload;
                    transactionEntriesLength = Store.AdmitPut(transactionEntriesLength, key, payload.Length);
                    changes?.Add(new(previous, RecordFingerprints.Digest(payload)));
                }
            }
            using var publication = LinkedReads?.Begin();
            if (committedCount != 0)
            {
                await using var transaction = await Store.BeginBatchAsync(cancellationToken).ConfigureAwait(false);
                foreach (var item in prepared)
                {
                    if (EnvelopeWriteOutcome.IsNoChange(item.Envelope)) continue;
                    await transaction.SaveOwnedAsync(item.Envelope.EnvelopeCacheKey, item.Payload, cancellationToken)
                        .ConfigureAwait(false);
                }

                publication?.Committing();
                try
                {
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (publication is not null && Store.IsAdmissionRejection(error))
                {
                    // Admission was refused. The engine independently rejects reads after uncertain commits.
                    publication.Complete();
                    throw;
                }

                // Once the batch is committed, an anchor failure cannot be an admission rejection.
                if (changes is not null)
                    await _protection!.CommitAsync(changes).ConfigureAwait(false);
            }

            var results = new TContract[prepared.Count];
            for (var index = 0; index < prepared.Count; index++)
            {
                var item = prepared[index];
                var saved = _revisions.Publish(materialized[index], item.Envelope);
                if (!EnvelopeWriteOutcome.IsNoChange(item.Envelope))
                {
                    CommittedWriteCapture<TContract>.Remember(
                        item.Envelope,
                        item.Payload,
                        _serializer,
                        _envelopeLifecycle,
                        CreateSerializerContext(item.Envelope.EnvelopeCacheKey), item.IndexValues);
                    CacheEnvelope(item.Envelope, saved, item.Payload);
                }
                ReleaseReservation(item);
                releasedReservations++;
                results[index] = saved;
            }

            writeGuard.Dispose(); // Publication is complete; user callbacks must not run under entity writer guards.
            if (publication is not null)
            {
                for (var index = 0; index < prepared.Count; index++)
                {
                    var committed = prepared[index].Envelope;
                    if (!EnvelopeWriteOutcome.IsNoChange(committed))
                        publication.Record(committed.EnvelopeCacheKey, results[index], EnvelopeCommitOrder.Get(committed),
                            prepared[index].IndexValues);
                }
                publication.Complete();
            }
            Interlocked.Add(ref _totalMutations, committedCount);
            if (_storagePolicy.RaiseNotifications)
            {
                for (var index = 0; index < prepared.Count; index++)
                {
                    if (EnvelopeWriteOutcome.IsNoChange(prepared[index].Envelope)) continue;
                    await ContractStored(prepared[index].Envelope, CancellationToken.None).ConfigureAwait(false);
                    if (prepared[index].IsNew)
                    {
                        await ContractAdded(prepared[index].Envelope, CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }

            return results;
        }
        finally
        {
            // A released key may already have been reserved again by another writer.
            for (var index = releasedReservations; index < prepared.Count; index++)
                ReleaseReservation(prepared[index]);
        }
    }

    public async ValueTask<bool> DeleteAsync(
        TContract contractInstance,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contractInstance);
        await EnsureInitializedAsync(hydrateOnInitialize: false, cancellationToken).ConfigureAwait(false);
        var envelope = contractInstance.Envelope
            ?? throw new InvalidOperationException("The object has not been persisted by InterfaceDB.");
        if (envelope.State == StorageObjectState.Deleted)
        {
            return false;
        }

        var key = envelope.EnvelopeCacheKey;
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        using var writeGuard = await _revisions.AcquireAsync(key, cancellationToken).ConfigureAwait(false);
        var stored = _protection is null ? null : await Store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        var previous = _protection is null ? default :
            await _protection.VerifyAsync(key, stored, cancellationToken).ConfigureAwait(false);
        var current = await _revisions.ReadCommittedRevisionAsync(key, ct => _protection is null ? Store.GetAsync(key, ct) : ValueTask.FromResult(stored), cancellationToken).ConfigureAwait(false);
        await _revisions.PrepareAsync(envelope, false, current, ct => _protection is null ? Store.GetAsync(key, ct) : ValueTask.FromResult(stored), cancellationToken, deleting: true).ConfigureAwait(false);
        using var publication = LinkedReads?.Begin();
        bool deleted;
        publication?.Committing();
        try
        {
            deleted = await Store.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (publication is not null && Store.IsAdmissionRejection(error))
        {
            // Admission was refused. The engine independently rejects reads after uncertain commits.
            publication.Complete();
            throw;
        }
        if (!deleted)
        {
            publication?.Complete();
            return false;
        }

        if (_protection is not null)
            await _protection.CommitAsync(previous, null).ConfigureAwait(false);
        _revisions.Committed(key, null);
        EnvelopeCommitOrder.Stamp(envelope);
        envelope.State = StorageObjectState.Deleted;
        RemoveCachedEnvelope(key);
        writeGuard.Dispose();
        publication?.Record(key, null, EnvelopeCommitOrder.Get(envelope));
        publication?.Complete();
        Interlocked.Increment(ref _totalMutations);
        if (_storagePolicy.RaiseNotifications)
        {
            await ContractDeleted(envelope, CancellationToken.None).ConfigureAwait(false);
        }

        return true;
    }

    private async ValueTask<PreparedWrite> PrepareWriteAsync(
        TContract instance,
        CancellationToken cancellationToken)
    {
        if (instance.Envelope?.State == StorageObjectState.Deleted)
        {
            throw new InvalidOperationException("A deleted storage object cannot be written again.");
        }

        var isNew = instance.Envelope is null
            || string.IsNullOrWhiteSpace(instance.Envelope.EnvelopeCacheKey);
        var existingPhysicalKey = instance.Envelope?.EnvelopeCacheKey;
        var staging = isNew ? _envelopeLifecycle as IStagedEnvelopeLifecycle<TContract> : null;
        var envelope = staging?.Stage(instance) ?? await _envelopeLifecycle.WrapAsync(instance).ConfigureAwait(false);
        var reserved = false;
        try
        {
            if (isNew)
            {
                reserved = await ResolveAndReserveNewIdentityAsync(envelope, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(existingPhysicalKey))
                {
                    throw new InvalidDataException($"A persisted {_provider} envelope has no physical storage key.");
                }

                envelope.EnvelopeCacheKey = existingPhysicalKey;
            }

            staging?.Seal(envelope);
            envelope.Location = envelope.EnvelopeCacheKey;
            envelope.ImplementationTypeName = instance.GetType().AssemblyQualifiedName
                ?? instance.GetType().FullName
                ?? instance.GetType().Name;
            envelope.State = StorageObjectState.Active;
            return new PreparedWrite(
                envelope,
                [],
                isNew,
                reserved);
        }
        catch
        {
            if (reserved)
            {
                _reservedKeys.TryRemove(envelope.EnvelopeCacheKey, out _);
            }

            if (staging is null && envelope.ObjectInstance is not null)
            {
                _ = _envelopeLifecycle.Unwrap(envelope);
            }

            throw;
        }
    }

    private async ValueTask<PreparedWrite> PreparePayloadAsync(PreparedWrite item, byte[]? stored, CancellationToken token)
    {
        var key = item.Envelope.EnvelopeCacheKey;
        // Reuse a read needed for a cold revision. A cache miss must never become
        // two storage reads just because this update is eligible for comparison.
        async ValueTask<byte[]?> Read(CancellationToken ct)
        {
            if (_protection is null && stored is null) stored = await Store.GetAsync(key, ct).ConfigureAwait(false);
            return stored;
        }
        var current = await _revisions.ReadCommittedRevisionAsync(key, Read, token).ConfigureAwait(false);
        bool compare = _storagePolicy.SkipUnchangedSaves && _protection is null &&
            _revisions.TryPrepareComparison(item.Envelope, item.IsNew, current, token);
        var envelope = compare ? item.Envelope :
            await _revisions.PrepareAsync(item.Envelope, item.IsNew, current, Read, token).ConfigureAwait(false);
        if (EnvelopeWriteOutcome.IsNoChange(envelope)) return item with { Envelope = envelope };

        var context = CreateSerializerContext(key);
        object?[]? values = null;
        byte[] bytes;
        if (_scalarWriter is not null && LinkedReads is not null &&
            _scalarWriter.TrySerialize(envelope, out var encoded, out var captured))
        {
            if (captured.Length != _contractIndexCount)
                throw new InvalidDataException("Captured values do not match the contract index schema.");
            bytes = encoded;
            values = captured;
        }
        else bytes = ContextualObjectSerialization.Serialize(_serializer, envelope, context);
        if (compare)
        {
            // A cold revision supplied the bytes above. For a warm revision, a
            // difference can establish an ordinary write without a second read.
            // Skipping always requires verified equality of the complete payload.
            bool same = stored is not null ? stored.AsSpan().SequenceEqual(bytes)
                : !KnownDifferent(key, envelope.RevisionTimestampUtcMicroseconds, bytes) &&
                  await RecordPayloadComparison.MatchesAsync(Store, key, bytes, token).ConfigureAwait(false);
            envelope = _revisions.CompleteComparison(envelope, same, ref bytes, token);
            if (EnvelopeWriteOutcome.IsNoChange(envelope)) return item with { Envelope = envelope };
        }
        var payload = ValidateStoredPayload(bytes, "Serialized payload");
        CommittedCacheCopies<TContract>.Remember(envelope, payload, _serializer, _envelopeLifecycle,
            _storagePolicy, context, fromStorage: false, copies: CacheCopies);
        return item with { Envelope = envelope, Payload = payload, IndexValues = values };
    }

    internal async ValueTask ReplaceEncryptedPayloadIfUnchangedAsync(
        string key,
        byte[] expectedPayload,
        byte[] replacementPayload,
        CancellationToken cancellationToken)
    {
        ValidateStoredPayload(replacementPayload, "Rotated payload");
        using var writeGuard = await _revisions.AcquireAsync(key, cancellationToken).ConfigureAwait(false);
        var current = await Store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (current is null || !current.AsSpan().SequenceEqual(expectedPayload))
        {
            return;
        }

        var previous = _protection is null ? default :
            await _protection.VerifyAsync(key, current, cancellationToken).ConfigureAwait(false);
        await Store.SaveOwnedAsync(key, replacementPayload, cancellationToken)
            .ConfigureAwait(false);
        if (_protection is not null)
            await _protection.CommitAsync(previous, replacementPayload).ConfigureAwait(false);
    }

    private readonly record struct PreparedWrite(
        IObjectEnvelope<TContract> Envelope,
        byte[] Payload,
        bool IsNew,
        bool Reserved,
        object?[]? IndexValues = null);
}
