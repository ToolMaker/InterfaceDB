// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Queries;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp.Repositories;

/// <summary>
/// The contract planner and its own change cursor for one account-bound client.
/// Only scalar index values and key metadata survive a lease. Never retain a
/// predicate, envelope, session, or authorization decision here.
/// </summary>
internal sealed class RepositorySearchIndex<TContract>(SearchIndexServices factory,
    SearchIndexDefinition[]? projection = null) : IDisposable
    where TContract : class, IStoredContract<TContract>
{
    // Remote candidates cost an authenticated transfer as well as a local decode.
    // Permit small intersections when their estimated savings justify the work.
    private static readonly SearchQueryPlannerOptions Remote = new(
        SearchQueryPlannerOptions.MetadataOnly.ObjectLoadCost * 4, MinimumIntersectionCandidates: 1);
    private readonly ITypedSearchIndex<TContract> _indexes = factory.Create<TContract>(Remote,
        projection ?? SearchIndexDiscovery.Discover(typeof(TContract))
            .Where(d => (d.Mode & SearchIndexMode.All) != 0)
            .Select(d => d with { Mode = d.Mode & SearchIndexMode.All, Encoded = false }).ToArray());

    internal bool Matches(SearchIndexDefinition[] other) => projection is not null && projection.Length == other.Length
        && projection.Zip(other).All(p => p.First.Path == p.Second.Path && p.First.Mode == p.Second.Mode);

    internal HashSet<string> Select(AuthorizedSearchPage<TContract> page, CancellationToken token)
    {
        page.Select(_indexes, token);
        if (page.Execution is { } work)
        {
            work.Location = "TCP / authorized client index";
            work.BindRevisions(key => Directory.TryGet(key, out var entry) ? entry.Revision : 0);
        }
        return page.Hits!.Select(h => h.Key).ToHashSet(StringComparer.Ordinal);
    }
    internal RepositoryKeyDirectory Directory { get; } = new();

    internal static bool Supported(TcpRepositoryOptions<TContract> options, IEncodedEnvelopeStore store,
        IObjectSerializer<TContract> serializer)
    {
        const EncodedStoreCapabilities required = EncodedStoreCapabilities.Read
            | EncodedStoreCapabilities.Enumerate | EncodedStoreCapabilities.GetMany;
        return CanRetain(options, serializer) && (store.Capabilities & required) == required;
    }

    // A projected view can vary by request even with an unchanged store cursor.
    // Never retain field values from a decrypted object or a custom codec.
    internal static bool CanRetain(TcpRepositoryOptions<TContract> options, IObjectSerializer<TContract> serializer)
        => options.UseChangeTrackingForSearches
            && options.StoragePolicy.ObjectCacheMode == StorageObjectCacheMode.MetadataOnly
            && options.RecordProjection is null && serializer is IStableIndexValueDecoder { SupportsRetainedIndexValues: true }
            && options.ScopedKeys is null && options.Encryptor is { IsPassthrough: true }
            && !TcpRepositoryOptions<TContract>.RequiresEncryptedCache;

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
            _indexes.UpsertProjected(key, entity, token);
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
