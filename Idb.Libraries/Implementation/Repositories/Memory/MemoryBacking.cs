// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories.Envelopes;

namespace InterfaceDB.Repositories.Adapters.Memory;

/// <summary>Local persistence subscriber. Delivery must preserve the physical key and the accepted revision.</summary>
internal interface IMemoryBacking<T> where T : class, IStoredContract<T>
{
    string Name { get; }
    StorageDurabilityMode Durability { get; }
    // A nonzero limit promises one atomic conditional write for an eligible group.
    // The caller owns the window and may reuse its slots after ApplyWindowAsync returns.
    (int Count, int Bytes) QueuedSaveLimits => default;
    long ReadRevisionFloor();
    IAsyncEnumerable<T> LoadAsync(CancellationToken cancellationToken);
    ValueTask<int> ApplyWindowAsync(ReadOnlyMemory<MemoryChange<T>> changes);
    ValueTask ReleaseOnShutdownFailureAsync();
}

internal sealed class RepositoryBacking<T>(string name, IEnvelopeMetadataRepository<T> repository, string version,
    IEnvelopeRepository<T> storage)
    : IMemoryBacking<T> where T : class, IStoredContract<T>
{
    public string Name => name;
    public StorageDurabilityMode Durability => repository.CommitDurability;
    public ValueTask ReleaseOnShutdownFailureAsync()
    {
        if (storage is IAsyncDisposable owner) return owner.DisposeAsync();
        (storage as IDisposable)?.Dispose();
        return ValueTask.CompletedTask;
    }

    public long ReadRevisionFloor() => repository is IRevisionFloor floor ? floor.ReadRevisionFloor()
        : throw new NotSupportedException("A backing repository must expose its persistent revision floor.");

    public async IAsyncEnumerable<T> LoadAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
        RepositoryDataAvailability.RequireComplete(repository);
        if (repository.RunningVersion != version)
            throw new InvalidDataException("Memory and backing repositories require the same running contract version.");
        await foreach (var item in repository.QueryManyAsync(static _ => true, cancellationToken).ConfigureAwait(false))
            yield return item;
        RepositoryDataAvailability.RequireComplete(repository);
    }

    public (int Count, int Bytes) QueuedSaveLimits =>
        storage is IConditionalBatchStorage limits && repository is IConditionalBatchStager<T>
            ? (limits.MaximumConditionalBatchSize, limits.MaximumConditionalBatchBytes) : default;

    private static EnvelopeWriteCondition Import(MemoryChange<T> change)
        => new(change.PreviousRevision ?? 0, EnvelopeRevisionAction.Import,
            change.Record!.Revision, ExpectedMissing: change.PreviousRevision is null);

    private void Confirm(T saved, MemoryChange<T> change, byte[]? metadata)
    {
        if (saved.Envelope is not { } result || result.EnvelopeCacheKey != change.Key
            || result.RevisionTimestampUtcMicroseconds != change.Record!.Revision || result.VersionTag != version
            || !(result.ExtensionMetadata ?? []).AsSpan().SequenceEqual(metadata ?? []))
            throw new InvalidDataException("The backing repository acknowledged a different record.");
    }

    public async ValueTask<int> ApplyWindowAsync(ReadOnlyMemory<MemoryChange<T>> changes)
    {
        RepositoryDataAvailability.RequireComplete(repository);
        if (repository.RunningVersion != version)
            throw new InvalidOperationException("The backing contract changed during memory repository operation.");
        // The delivery stream supplies one accepted batch or a bounded group of eligible saves.
        // Quiet imports, metadata changes and deletes stay separate. Never replay a failed window.
        if (changes.Length > 1 && storage is IConditionalBatchStorage limits && repository is IConditionalBatchStager<T> stager)
        {
            var bound = Math.Min(changes.Length, limits.MaximumConditionalBatchSize);
            var count = 0;
            while (count < bound && changes.Span[count].IsOrdinarySave) count++;
            if (count > 1)
            {
                var items = new T[count];
                var metadataByIndex = new byte[]?[count];
                for (var i = 0; i < count; i++)
                {
                    var item = changes.Span[i];
                    var copy = item.Record!.Snapshot.Materialize();
                    var metadata = metadataByIndex[i] = copy.Envelope!.ExtensionMetadata;
                    var detached = items[i] = MemoryCodec<T>.Detach(copy);
                    await stager.StageAsync(detached, item.Key, metadata, Import(item)).ConfigureAwait(false);
                }
                var saved = await repository.SaveManyAsync(items, CancellationToken.None).ConfigureAwait(false);
                if (saved.Count != count) throw new InvalidDataException("The backing batch returned an incomplete result.");
                for (var i = 0; i < count; i++) Confirm(saved[i], changes.Span[i], metadataByIndex[i]);
                return count;
            }
        }
        var change = changes.Span[0];
        if (change.Record is { } row)
        {
            // A fresh detached graph per target. Neither encrypted fields nor provider locators are shared.
            var copy = row.Snapshot.Materialize();
            var metadata = copy.Envelope!.ExtensionMetadata;
            var value = MemoryCodec<T>.Detach(copy);
            var condition = change.BeforeMetadataChange is { } before
                ? new EnvelopeWriteCondition(row.Revision, EnvelopeRevisionAction.MetadataOnly,
                    ExpectedExtensionMetadata: before.Materialize().Envelope!.ExtensionMetadata)
                : Import(change);
            var saved = change.QuietImport
                ? await ((IEnvelopeImportRepository<T>)repository).ImportWithoutNotificationsAsync(
                    value, change.Key, row.Revision, metadata, CancellationToken.None).ConfigureAwait(false)
                : await repository.SaveWithExtensionMetadataAsync(value, change.Key,
                    metadata, condition, CancellationToken.None).ConfigureAwait(false);
            Confirm(saved, change, metadata);
            return 1;
        }

        // Let the target recover its own location and recheck the expected revision under its write guard.
        await foreach (var candidate in repository.QueryManyByStorageKeyAsync(change.Key).ConfigureAwait(false))
        {
            if (candidate.Envelope is not { } current || current.EnvelopeCacheKey != change.Key) continue;
            if (current.RevisionTimestampUtcMicroseconds != change.PreviousRevision)
                throw new InvalidOperationException("The backing revision changed before delete.");
            EnvelopeWriteCoordinator<T>.SetCondition(current, new(current.RevisionTimestampUtcMicroseconds));
            if (!await repository.DeleteAsync(candidate).ConfigureAwait(false))
                throw new InvalidOperationException("The backing repository did not confirm deletion.");
            return 1;
        }
        throw new InvalidOperationException("The expected backing record is missing.");
    }
}
