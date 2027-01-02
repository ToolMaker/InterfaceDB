// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Tools.Designer.Workspace;

internal sealed partial class StudioHost
{
    public StudioLayerInfo[] DescribeLayers(AuthenticatedIdentity identity)
    {
        Require(identity, false);
        var canRead = _access.CanRead(identity);
        var layers = _sources.Values.Select(s => s.Layers(identity, canRead)).OfType<StudioLayerInfo>().ToArray();
        Require(identity, false);
        return layers;
    }

    private IStudioSource Source(AuthenticatedIdentity identity, string alias, CacheRead mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Require(identity, true);
        if (!Enum.IsDefined(mode) || !StudioLimits.ValidAlias(alias) || !_sources.TryGetValue(alias, out var source))
            throw new UnauthorizedAccessException();
        return source;
    }

    public async ValueTask<StudioPageRead> ReadRecordsAsync(AuthenticatedIdentity identity, string alias, int offset,
        CacheRead mode, CancellationToken token = default)
    {
        if (!StudioLimits.ValidOffset(offset)) throw new UnauthorizedAccessException();
        var result = await Source(identity, alias, mode, token).RecordsAsync(identity, offset, mode, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        Require(identity, true);
        return result;
    }

    public async ValueTask<StudioReportRead> ReadReportAsync(AuthenticatedIdentity identity, string alias, GroupQuery group,
        CacheRead mode, CancellationToken token = default)
    {
        var result = await Source(identity, alias, mode, token).ReportAsync(identity, group, mode, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        Require(identity, true);
        return result;
    }
}

internal sealed partial class StudioSource<T>
{
    public StudioLayerInfo? Layers(AuthenticatedIdentity identity, bool canRead)
    {
        if (layer is null || Authorize(identity) is not { } binding) return null;
        var profile = binding.Records as IRepositoryReadProfile;
        var placement = profile?.Placement ?? (binding.Records.RepositoryType == ContractRepositoryType.Remote
            ? RepositoryPlacement.Remote : RepositoryPlacement.Unspecified);
        var allow = canRead && schema.CanRead;
        var pagesAllowed = allow && layer.AllowRecordCache && CanCache(binding);
        var reportsAllowed = allow && binding.Records is IReportSource<T> { SupportsReportScan: true };
        var totalsAllowed = reportsAllowed && layer.AllowReportCache && CanCache(binding);
        return new(Alias, placement, profile?.ObjectCacheMode, pagesAllowed, totalsAllowed,
            reportsAllowed ? [.. layer.Dimensions] : [], reportsAllowed ? [.. layer.Measures] : [], layer.LifetimeSeconds,
            pagesAllowed ? layer.DefaultRecordRead : CacheRead.Bypass, totalsAllowed ? layer.DefaultReportRead : CacheRead.Bypass)
        {
            MemoryWrites = binding.Records.RepositoryType == ContractRepositoryType.Memory ? profile?.MemoryWrites : null
        };
    }

    // A hit skips the repository call. Never skip a remote/session validation or silently switch a
    // remote-first or peer-managed repository to a local read, even if the host requested caching.
    private static bool CanCache(StudioRepository<T> binding) =>
        binding.Records is IRepositoryReadProfile { Placement: RepositoryPlacement.Local, SupportsDetachedReads: true }
        && binding.Records.RepositoryType != ContractRepositoryType.Remote;

    private async ValueTask<(StudioReadSource Source, DateTimeOffset? At, TValue? Value)> ReadLayerAsync<TValue>(
        AuthenticatedIdentity identity, int? offset, GroupQuery? query, CacheRead mode, bool enabled,
        ICache<TValue> cache, Func<StudioRepository<T>, ValueTask<TValue>> load, CancellationToken token)
        where TValue : class
    {
        if (layer?.SnapshotId is null || !schema.CanRead || (!enabled && mode != CacheRead.Bypass) ||
            Authorize(identity) is not { } binding || identity.SecurityIdentity is not { } user ||
            mode != CacheRead.Bypass && !CanCache(binding) ||
            query is not null && binding.Records is not IReportSource<T> { SupportsReportScan: true } ||
            string.IsNullOrWhiteSpace(user.UserId)) throw new UnauthorizedAccessException();
        if (binding.Records is IRepositoryDataAvailability { IsDataComplete: false } ||
            layer.SnapshotId(identity) is not { } generation || generation == Guid.Empty)
            return (StudioReadSource.Changed, null, null);
        var memory = binding.Records.RepositoryType == ContractRepositoryType.Memory;
        if (memory && mode != CacheRead.CacheOnly)
            await binding.Records.InitializeAsync(token).ConfigureAwait(false);
        var snapshot = memory ? (binding.Records as IRepositoryReadProfile)?.MemorySnapshotId : null;
        if (memory && (snapshot is null || snapshot == Guid.Empty)) return (StudioReadSource.Changed, null, null);
        var key = binding.Key(Alias, user, generation, offset, query) with { MemorySnapshot = snapshot };
        bool StillCurrent()
        {
            token.ThrowIfCancellationRequested();
            if (Authorize(identity) is not { } current || !current.SameDataSet(binding) ||
                identity.ExpiresAt <= clock.GetUtcNow() || mode != CacheRead.Bypass && !CanCache(current) ||
                query is not null && current.Records is not IReportSource<T> { SupportsReportScan: true })
                throw new UnauthorizedAccessException();
            return layer.SnapshotId(identity) == generation &&
                (!memory || (current.Records as IRepositoryReadProfile)?.MemorySnapshotId == snapshot) &&
                current.Records is not IRepositoryDataAvailability { IsDataComplete: false };
        }

        TValue? result = null;
        DateTimeOffset at = default;
        var hit = mode is CacheRead.CacheOnly or CacheRead.ReadThrough && cache.TryRead(key, out result, out at);
        if (!hit && mode == CacheRead.CacheOnly) return (StudioReadSource.Miss, null, null);

        // A concurrent viewer may have populated the key between the miss and acquiring the lease.
        // Waiters check their own scope again and take a private copy rather than a shared result.
        using var lease = !hit && mode == CacheRead.ReadThrough
            ? await fills.EnterAsync(key, token).ConfigureAwait(false) : null;
        if (lease is not null)
        {
            if (!StillCurrent()) return (StudioReadSource.Changed, null, null);
            hit = cache.TryRead(key, out result, out at);
        }
        if (!hit)
        {
            at = clock.GetUtcNow();
            try { result = await load(binding).ConfigureAwait(false); }
            catch (Exception error) when (query is not null && error is GroupLimitException or OverflowException)
            { return (StudioReadSource.Limit, null, null); }
        }
        if (!StillCurrent()) return (StudioReadSource.Changed, null, null);
        if (!hit && mode != CacheRead.Bypass)
            cache.Store(key, result!, at, TimeSpan.FromSeconds(layer.LifetimeSeconds));
        return (hit ? StudioReadSource.Cache : StudioReadSource.Repository, at, result);
    }

    public async ValueTask<StudioPageRead> RecordsAsync(AuthenticatedIdentity identity, int offset, CacheRead mode, CancellationToken token)
    {
        if (layer?.AllowRecordCache != true) throw new UnauthorizedAccessException();
        var r = await ReadLayerAsync(identity, offset, null, mode, true, pages,
            binding => ReadBoundAsync(identity, binding, offset, token), token).ConfigureAwait(false);
        return new(r.Source, r.At, r.Value);
    }

    public async ValueTask<StudioReportRead> ReportAsync(AuthenticatedIdentity identity, GroupQuery query, CacheRead mode,
        CancellationToken token)
    {
        PropertyInfo? measure = null;
        if (schema.LayerFields is not { } fields || layer is null || query is null || !Enum.IsDefined(query.Operation) ||
            !StudioLimits.ValidAlias(query.Dimension) || !fields.Dimensions.TryGetValue(query.Dimension, out var dimension) ||
            (query.Operation == GroupOperation.Count ? query.Measure is not null :
                !StudioLimits.ValidAlias(query.Measure) || !fields.Measures.TryGetValue(query.Measure!, out measure)))
            throw new UnauthorizedAccessException();

        var r = await ReadLayerAsync(identity, null, query, mode, layer.AllowReportCache, reports,
            binding => grouping.CalculateAsync(query.Operation, Inputs((IReportSource<T>)binding.Records, dimension, measure, token),
                layer.MaximumRows, layer.MaximumGroups, token), token).ConfigureAwait(false);
        return new(r.Source, r.At, r.Value);
    }

    private static async IAsyncEnumerable<GroupInput> Inputs(IReportSource<T> source, PropertyInfo dimension, PropertyInfo? measure,
        [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var entity in source.ScanForReportAsync(token).WithCancellation(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            var key = dimension.GetValue(entity);
            var label = key switch
            {
                null => null,
                decimal number => number.ToString("G29", CultureInfo.InvariantCulture),
                DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
                DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
                DateOnly d => d.ToString("O", CultureInfo.InvariantCulture),
                _ => Convert.ToString(key, CultureInfo.InvariantCulture)
            };
            var value = measure?.GetValue(entity);
            yield return new(label, value is null ? null : Convert.ToDecimal(value, CultureInfo.InvariantCulture));
        }
    }
}
