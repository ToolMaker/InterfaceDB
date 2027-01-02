// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Security.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Tools.Designer.Workspace;

internal interface IStudioSource
{
    string Alias { get; }
    string Key { get; }
    Type Contract { get; }
    StudioContract? Describe(AuthenticatedIdentity identity, bool canRead);
    StudioLayerInfo? Layers(AuthenticatedIdentity identity, bool canRead);
    ValueTask<StudioPageRead> RecordsAsync(AuthenticatedIdentity identity, int offset, CacheRead mode, CancellationToken token);
    ValueTask<StudioReportRead> ReportAsync(AuthenticatedIdentity identity, GroupQuery query, CacheRead mode, CancellationToken token);
    ValueTask<StudioPage> ReadAsync(AuthenticatedIdentity identity, int offset, CancellationToken cancellationToken);
}

internal sealed partial class StudioSource<T>(StudioSchema<T> schema, Func<AuthenticatedIdentity, StudioRepository<T>?> resolve,
    StudioLayerOptions? layer, IGroup grouping, ICache<StudioPage> pages, ICache<GroupResult> reports,
    IStudioCacheFills fills, TimeProvider clock)
    : IStudioSource where T : class, IStoredContract<T>
{
    public string Alias => schema.Alias;
    public string Key => schema.Key;
    public Type Contract => typeof(T);

    private StudioRepository<T>? Authorize(AuthenticatedIdentity identity)
    {
        var binding = resolve(identity);
        return binding is not null && identity.SecurityIdentity is { } user && binding.Allows(user, schema.Access)
            ? binding : null;
    }

    public StudioContract? Describe(AuthenticatedIdentity identity, bool canRead) =>
        Authorize(identity) is { } binding ? schema.Describe(binding, canRead) : null;

    public async ValueTask<StudioPage> ReadAsync(AuthenticatedIdentity identity, int offset, CancellationToken cancellationToken)
    {
        var binding = Authorize(identity);
        if (binding is null || !schema.CanRead) throw new UnauthorizedAccessException();
        return await ReadBoundAsync(identity, binding, offset, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<StudioPage> ReadBoundAsync(AuthenticatedIdentity identity, StudioRepository<T> binding,
        int offset, CancellationToken cancellationToken)
    {
        var rows = new List<StudioRow>();
        var remaining = StudioLimits.MaximumPageCharacters;
        int skipped = 0;
        int? next = null;
        await foreach (var item in binding.Records.QueryManyAsync(static _ => true, cancellationToken)
            .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (skipped++ < offset) continue;
            if (rows.Count == StudioLimits.PageSize)
            {
                if (offset < StudioLimits.MaximumOffset) next = offset + StudioLimits.PageSize;
                break;
            }
            rows.Add(schema.Project(item, ref remaining));
        }
        cancellationToken.ThrowIfCancellationRequested();
        // Never publish a late result across an account switch, permission change or store replacement.
        if (Authorize(identity) is not { } current || !current.SameDataSet(binding))
            throw new UnauthorizedAccessException();
        return new(Alias, offset, next, rows.ToArray());
    }
}

internal sealed partial class StudioHost : IStudioHost, IStudioLayerHost
{
    private readonly Dictionary<string, IStudioSource> _sources;
    private readonly IStudioAccessPolicy _access;
    private readonly IServiceProvider _provider;
    private readonly TimeProvider _clock;

    public StudioHost(IEnumerable<IStudioSource> sources, IStudioAccessPolicy access, IServiceProvider provider, TimeProvider clock)
    {
        _sources = sources.ToDictionary(s => s.Alias, StringComparer.Ordinal);
        if (_sources.Count > 1)
        {
            var keys = new HashSet<(Type Contract, string Key)>(_sources.Count);
            foreach (var source in _sources.Values)
                if (!keys.Add((source.Contract, source.Key)))
                    throw new InvalidOperationException("Use a unique repository key per Studio registration of the same interface.");
        }
        _access = access;
        _provider = provider;
        _clock = clock;
    }

    private void Require(AuthenticatedIdentity identity, bool data)
    {
        if (identity?.Principal.Identity?.IsAuthenticated != true || identity.ExpiresAt <= _clock.GetUtcNow()
            || identity.SecurityIdentity is null || !_access.CanOpen(identity) || (data && !_access.CanRead(identity)))
            throw new UnauthorizedAccessException();
    }

    public StudioCatalogue GetCatalogue(AuthenticatedIdentity identity)
    {
        Require(identity, false);
        var read = _access.CanRead(identity);
        var contracts = _sources.Values.Select(s => s.Describe(identity, read)).OfType<StudioContract>()
            .OrderBy(s => s.Alias, StringComparer.Ordinal).ToArray();
        var visible = contracts.Select(c => _sources[c.Alias]).ToDictionary(s => (s.Contract, s.Key), s => s.Alias);
        // Relationship metadata is descriptive only. Never use it to select a repository for a read.
        var links = new List<StudioLink>();
        foreach (var definition in _provider.GetKeyedServices<RelationshipDefinition>(KeyedService.AnyKey))
        {
            if (visible.TryGetValue((definition.SourceContract, definition.Source), out var source) &&
                visible.TryGetValue((definition.TargetContract, definition.Target), out var target))
                links.Add(new(source, definition.SourcePath, target, definition.TargetPath));
        }
        Require(identity, false);
        return new(identity.ExpiresAt, contracts, links.Distinct().ToArray());
    }

    public async ValueTask<StudioPage> ReadPageAsync(AuthenticatedIdentity identity, string alias, int offset,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Require(identity, true);
        if (!StudioLimits.ValidOffset(offset) || !StudioLimits.ValidAlias(alias) || !_sources.TryGetValue(alias, out var source))
            throw new UnauthorizedAccessException();
        var page = await source.ReadAsync(identity, offset, cancellationToken).ConfigureAwait(false);
        Require(identity, true);
        return page;
    }
}
