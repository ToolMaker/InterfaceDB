// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Relationships;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using InterfaceDB.Engine.Storage.Files;

namespace InterfaceDB.Engine.Indexes;

public static class IndexPlacementRegistration
{
    /// <summary>Register a private index over a stable source and a dedicated singleton entry store.</summary>
    public static IServiceCollection AddPlacedIndex<TSource, TEntry>(this IServiceCollection services,
        string name, string sourceRepository, string indexRepository,
        Expression<Func<TSource, TEntry>> projection, IndexPlacementOptions? options = null)
        where TSource : class, IStoredContract<TSource>
        where TEntry : class, IStoredContract<TEntry>, IPlacedIndexEntry
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRepository);
        ArgumentException.ThrowIfNullOrWhiteSpace(indexRepository);
        ArgumentNullException.ThrowIfNull(projection);
        options ??= new();
        if (options.MaximumEntries < 1 || options.MaximumResults < 1 || !Enum.IsDefined(options.Location) ||
            !Enum.IsDefined(options.Consistency))
            throw new ArgumentOutOfRangeException(nameof(options));
        if (options.Consistency != IndexConsistency.Validated &&
            (string.IsNullOrWhiteSpace(options.JournalDirectory) || !Path.IsPathFullyQualified(options.JournalDirectory)))
            throw new ArgumentException("Coordinated indexes require a dedicated absolute JournalDirectory.", nameof(options));
        if (options.Consistency != IndexConsistency.Validated && services.Any(x =>
                !x.IsKeyedService && x.ImplementationInstance is RelationshipStore { Local: false } remote &&
                remote.Contract == typeof(TSource) && remote.Key == sourceRepository))
            throw new NotSupportedException("Coordinated placements require a local owner. Register the placement on the host.");
        var prerequisites = options.DependsOn.Distinct(StringComparer.Ordinal).ToArray();
        if (prerequisites.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("An index dependency must be named.", nameof(options));

        var from = new PlacementKey(typeof(TSource), sourceRepository);
        var to = new PlacementKey(typeof(TEntry), indexRepository);
        var definition = new PlacementDefinition(name, from, to, prerequisites, options.Consistency,
            sp => (IPlacementWorker)sp.GetRequiredKeyedService<IPlacedIndex<TSource, TEntry>>(name));
        services.AddSingleton(definition);
        if (options.Consistency != IndexConsistency.Validated)
        {
            services.AddKeyedSingleton<PlacementDelivery>(name, (sp, _) =>
                new(definition, options.JournalDirectory!, sp.GetRequiredService<PlacementPlan>(),
                    sp.GetKeyedService<IFilePublication>(sourceRepository) ?? sp.GetService<IFilePublication>()));
            services.TryAddKeyedSingleton<PlacementCoordinator<TSource>>(sourceRepository, (sp, _) =>
                new(sp.GetRequiredService<PlacementPlan>(), from, sp.GetRequiredKeyedService<RelationshipPublication<TSource>>(sourceRepository),
                    sp.GetKeyedService<IIndexTransactionStrategy>(sourceRepository) ?? sp.GetService<IIndexTransactionStrategy>()));
        }
        services.TryAddSingleton<PlacementPlan>();
        services.TryAddKeyedSingleton<RelationshipPublication<TSource>>(sourceRepository, (_, _) => new());
        services.TryAddKeyedSingleton<RelationshipPublication<TEntry>>(indexRepository, (_, _) => new());
        services.AddKeyedSingleton<IPlacedIndex<TSource, TEntry>>(name, (sp, _) =>
        {
            var plan = sp.GetRequiredService<PlacementPlan>();
            var source = sp.GetRequiredKeyedService<IRepository<TSource>>(sourceRepository);
            var entries = sp.GetRequiredKeyedService<IRepository<TEntry>>(indexRepository);
            var startup = sp.GetKeyedService<IIndexStartupPolicy>(name) ?? sp.GetService<IIndexStartupPolicy>();
            return new PlacedIndex<TSource, TEntry>(plan, definition, source, entries,
                new(projection), options, IndexStartup.Resolve(options.Startup, startup, new(typeof(TEntry), name, false)));
        });
        return services;
    }

    /// <summary>Validate the complete dependency graph before performing any index maintenance.</summary>
    public static ValueTask InitializePlacedIndexesAsync(this IServiceProvider provider, CancellationToken cancellationToken = default)
        => provider.GetService<PlacementPlan>()?.InitializeAsync(cancellationToken) ?? ValueTask.CompletedTask;
}

internal readonly record struct PlacementKey(Type Contract, string Store);
internal sealed record PlacementDefinition(string Name, PlacementKey Source, PlacementKey Target,
    string[] DependsOn, IndexConsistency Consistency, Func<IServiceProvider, IPlacementWorker> Worker);
internal readonly record struct PlacementStamp(long Source, long? Target, string? Cursor);
internal readonly record struct PlacementReceipt(IPlacementWorker Worker, PlacementStamp Stamp, IndexRefresh Result);
internal interface IPlacementWorker
{
    ValueTask<PlacementReceipt> RefreshAsync(CancellationToken token);
    ValueTask VerifyAsync(PlacementStamp stamp, CancellationToken token);
    void Require(string property, QueryAccessOperation operation);
}

// One graph per provider. No transitive closure tables or service resolution during registration.
internal sealed class PlacementPlan
{
    private readonly IServiceProvider _provider;
    private readonly Dictionary<string, PlacementDefinition> _nodes = new(StringComparer.Ordinal);
    private readonly List<PlacementDefinition> _ordered = [];
    private readonly Dictionary<PlacementKey, string> _owners = [];

    public PlacementPlan(IServiceProvider provider, IEnumerable<PlacementDefinition> registrations)
    {
        _provider = provider;
        foreach (var item in registrations)
        {
            if (!_nodes.TryAdd(item.Name, item) || !_owners.TryAdd(item.Target, item.Name))
                throw new InvalidOperationException("Each placed index needs a unique name and a dedicated target.");
        }

        var pending = new Dictionary<string, int>(StringComparer.Ordinal);
        var dependents = new Dictionary<string, List<PlacementDefinition>>(StringComparer.Ordinal);
        foreach (var item in _nodes.Values)
        {
            if (_owners.TryGetValue(item.Source, out var parent) && !item.DependsOn.Contains(parent))
                throw new InvalidOperationException($"Index '{item.Name}' must declare '{parent}' as a dependency.");
            if (item.Consistency == IndexConsistency.Transactional && parent is not null &&
                _nodes[parent].Consistency != IndexConsistency.Transactional)
                throw new InvalidOperationException("A transactional index requires a transactional source placement.");
            pending[item.Name] = item.DependsOn.Length;
            if (item.DependsOn.Length == 0) _ordered.Add(item);
            foreach (var name in item.DependsOn)
            {
                if (!_nodes.ContainsKey(name)) throw new InvalidOperationException($"Unknown index dependency '{name}'.");
                if (!dependents.TryGetValue(name, out var list)) dependents[name] = list = [];
                list.Add(item);
            }
        }
        for (var i = 0; i < _ordered.Count; i++)
            if (dependents.TryGetValue(_ordered[i].Name, out var list))
                foreach (var child in list)
                    if (--pending[child.Name] == 0) _ordered.Add(child);
        if (_ordered.Count != _nodes.Count) throw new InvalidOperationException("Cyclic index dependencies.");
    }

    internal IEnumerable<PlacementDefinition> Participants(PlacementKey source)
        => _ordered.Where(x => x.Source == source && x.Consistency != IndexConsistency.Validated);

    internal PlacementDelivery Delivery(PlacementDefinition item)
        => _provider.GetRequiredKeyedService<PlacementDelivery>(item.Name);

    internal IPlacementWorker Resolve(PlacementDefinition placement) => placement.Worker(_provider);

    internal IPlacementWorker? Owner(PlacementKey key)
        => _owners.TryGetValue(key, out var name) ? _nodes[name].Worker(_provider) : null;

    internal async ValueTask InitializeAsync(CancellationToken token)
    {
        var receipts = new List<PlacementReceipt>(_ordered.Count);
        foreach (var item in _ordered)
        {
            token.ThrowIfCancellationRequested();
            receipts.Add(await item.Worker(_provider).RefreshAsync(token).ConfigureAwait(false));
        }
        await VerifyAsync(receipts, token).ConfigureAwait(false);
    }

    internal async ValueTask<List<PlacementReceipt>?> PrepareAsync(PlacementDefinition item, CancellationToken token)
    {
        if (item.DependsOn.Length == 0) return null;
        var receipts = new List<PlacementReceipt>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<(PlacementDefinition Node, bool Ready)>();
        stack.Push((item, false));
        while (stack.TryPop(out var frame))
        {
            token.ThrowIfCancellationRequested();
            if (frame.Ready)
                receipts.Add(await frame.Node.Worker(_provider).RefreshAsync(token).ConfigureAwait(false));
            else if (seen.Add(frame.Node.Name))
            {
                if (frame.Node != item) stack.Push((frame.Node, true));
                foreach (var name in frame.Node.DependsOn) stack.Push((_nodes[name], false));
            }
        }
        return receipts;
    }

    internal static async ValueTask VerifyAsync(List<PlacementReceipt>? receipts, CancellationToken token)
    {
        if (receipts is null) return;
        foreach (var receipt in receipts)
            await receipt.Worker.VerifyAsync(receipt.Stamp, token).ConfigureAwait(false);
    }
}
