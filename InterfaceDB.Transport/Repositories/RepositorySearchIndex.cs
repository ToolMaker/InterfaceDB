using System.Linq.Expressions;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Encryption;
using Idb.Libraries.Implementation.Indexes;
using Idb.Libraries.Implementation.Serialization;

namespace Idb.Transport.Repositories;

/// <summary>
/// The contract planner and its own change cursor for one account-bound client.
/// Only scalar index values and key metadata survive a lease. Never retain a
/// predicate, envelope, session, or authorization decision here.
/// </summary>
internal sealed class RepositorySearchIndex<TContract>(SearchIndexServices factory) : IDisposable
    where TContract : class, IStoredContract<TContract>
{
    // Remote candidates cost an authenticated transfer as well as a local decode.
    // Permit small intersections when their estimated savings justify the work.
    private static readonly SearchQueryPlannerOptions Remote = new(
        SearchQueryPlannerOptions.MetadataOnly.ObjectLoadCost * 4, MinimumIntersectionCandidates: 1);
    private readonly SearchIndexStore<TContract> _indexes = new(Remote, factory);
    internal RepositoryKeyDirectory Directory { get; } = new();

    internal static bool Supported(TcpRepositoryOptions<TContract> options, IEncodedEnvelopeStore store,
        IObjectSerializer<TContract> serializer)
    {
        const EncodedStoreCapabilities required = EncodedStoreCapabilities.Read
            | EncodedStoreCapabilities.Enumerate | EncodedStoreCapabilities.GetMany;
        // A projected view can vary by request even with an unchanged store cursor.
        // Never retain field values from a decrypted object or a custom codec.
        return options.UseChangeTrackingForSearches && (store.Capabilities & required) == required
            && options.StoragePolicy.ObjectCacheMode == StorageObjectCacheMode.MetadataOnly
            && options.RecordProjection is null && serializer is IStableIndexValueDecoder { SupportsRetainedIndexValues: true }
            && options.ScopedKeys is null && options.Encryptor is EncryptionNone
            && !TcpRepositoryOptions<TContract>.RequiresEncryptedCache;
    }

    internal bool Refresh(HashSet<string>? changes, Dictionary<string, IObjectEnvelope<TContract>> current,
        StoragePolicy policy, CancellationToken token)
    {
        if (changes is null) _indexes.Clear();
        else
            foreach (var key in changes)
                if (!current.ContainsKey(key)) _indexes.Remove(key);

        using var bulk = changes is null ? _indexes.BeginBulkLoad() : null;
        foreach (var (key, envelope) in current)
        {
            token.ThrowIfCancellationRequested();
            if (!StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var entity) || entity is null
                || StorageObjectCachePolicy.ResolveObjectCacheMode(entity, policy) != StorageObjectCacheMode.MetadataOnly)
                return false;
            _indexes.Upsert(key, entity);
        }
        return true;
    }

    internal HashSet<string>? Select(Expression<Func<TContract, bool>> predicate)
        => _indexes.TryEvaluate(predicate);

    internal void Clear()
    {
        Directory.Clear();
        _indexes.Clear();
    }

    public void Dispose()
    {
        Directory.Clear();
        _indexes.Dispose();
    }
}
