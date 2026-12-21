using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Serialization;

namespace Idb.Libraries.Implementation.Repositories.Memory;

/// <summary>Local persistence subscriber. Delivery must preserve the physical key and the accepted revision.</summary>
internal interface IMemoryBacking<T> where T : class, IStoredContract<T>
{
    string Name { get; }
    StorageDurabilityMode Durability { get; }
    long ReadRevisionFloor();
    IAsyncEnumerable<T> LoadAsync(CancellationToken cancellationToken);
    ValueTask ApplyAsync(MemoryChange<T> change);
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

    public async ValueTask ApplyAsync(MemoryChange<T> change)
    {
        RepositoryDataAvailability.RequireComplete(repository);
        if (repository.RunningVersion != version)
            throw new InvalidOperationException("The backing contract changed during memory repository operation.");
        if (change.Record is { } row)
        {
            // A fresh detached graph per target. Neither encrypted fields nor provider locators are shared.
            var copy = row.Snapshot.Materialize();
            var metadata = copy.Envelope!.ExtensionMetadata;
            var value = MemoryCodec<T>.Detach(copy);
            var condition = change.BeforeMetadataChange is { } before
                ? new EnvelopeWriteCondition(row.Revision, EnvelopeRevisionAction.MetadataOnly,
                    ExpectedExtensionMetadata: before.Materialize().Envelope!.ExtensionMetadata)
                : new EnvelopeWriteCondition(change.PreviousRevision ?? 0, EnvelopeRevisionAction.Import,
                    row.Revision, ExpectedMissing: change.PreviousRevision is null);
            var saved = change.QuietImport
                ? await ((IEnvelopeImportRepository<T>)repository).ImportWithoutNotificationsAsync(
                    value, change.Key, row.Revision, metadata, CancellationToken.None).ConfigureAwait(false)
                : await repository.SaveWithExtensionMetadataAsync(value, change.Key,
                    metadata, condition, CancellationToken.None).ConfigureAwait(false);
            if (saved.Envelope is not { } result || result.EnvelopeCacheKey != change.Key
                || result.RevisionTimestampUtcMicroseconds != row.Revision || result.VersionTag != version
                || !(result.ExtensionMetadata ?? []).AsSpan().SequenceEqual(metadata ?? []))
                throw new InvalidDataException("The backing repository acknowledged a different record.");
            return;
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
            return;
        }
        throw new InvalidOperationException("The expected backing record is missing.");
    }
}
