// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Repositories;

public sealed class OrderedSeekStrategy : IPageStrategy, IIndexPageStrategy
{
    public string Name => "ordered-seek";
    public PageDelivery? Plan(PageRequest request) =>
        request.Shape.CanSeek && request.Shape.Consistency != PageConsistency.Stable && request.PageNumber is null
            ? new(PageTraversal.OrderedSeek, request.PageSize) : null;
    public IndexPageDelivery? Plan(IndexPageRequest request) =>
        request.Available.HasFlag(IndexPageAccess.OrderedSeek) ? new(IndexPageAccess.OrderedSeek) : null;
}

public sealed class RetainedResultStrategy : IPageStrategy, IIndexPageStrategy
{
    public string Name => "retained-results";
    public PageDelivery? Plan(PageRequest request) => request.Shape.Consistency != PageConsistency.Live
        ? new(PageTraversal.RetainedResults, request.PageSize) : null;
    public IndexPageDelivery? Plan(IndexPageRequest request) =>
        request.Available.HasFlag(IndexPageAccess.RetainedResults) ? new(IndexPageAccess.RetainedResults) : null;
}

public sealed class PositionalStrategy : IPageStrategy, IIndexPageStrategy
{
    public string Name => "positional";
    public PageDelivery? Plan(PageRequest request) => request.CanPosition && request.Shape.Consistency != PageConsistency.Stable
        ? new(PageTraversal.Positional, request.PageSize) : null;
    public IndexPageDelivery? Plan(IndexPageRequest request) =>
        request.Available.HasFlag(IndexPageAccess.Positional) ? new(IndexPageAccess.Positional) : null;
}

/// <summary>Explicit bounded scan of the matching prefix for a small live view.</summary>
public sealed class OffsetStrategy : IPageStrategy
{
    public string Name => "offset";
    public PageDelivery? Plan(PageRequest request) => request.Shape.CanSeek && request.Shape.Consistency != PageConsistency.Stable
        ? new(PageTraversal.Offset, request.PageSize) { AllowAutomatic = false } : null;
}

/// <summary>Keep every Nth matching order boundary in a versioned window.</summary>
public sealed class SparseCheckpointStrategy(int stride = 128) : IPageStrategy
{
    public string Name => "sparse-checkpoints";
    public PageDelivery? Plan(PageRequest request) => request.CanCheckpoint && request.Shape.Consistency != PageConsistency.Live
        ? new(PageTraversal.SparseCheckpoints, request.PageSize)
        {
            CheckpointStride = stride, AllowAutomatic = request.HasDenseMatches && request.PageNumber.HasValue
        } : null;
}

/// <summary>Consume a physical provider cursor in bounded batches, preserving complete membership.</summary>
public sealed class NativeIndexStrategy : IIndexPageStrategy
{
    public string Name => "native-cursor";
    public IndexPageDelivery? Plan(IndexPageRequest request) => request.Available.HasFlag(IndexPageAccess.Native)
        ? new(IndexPageAccess.Native, request.PageSize) : null;
}

public sealed class DefaultQueryPlanner : IQueryPlanner
{
    public QueryPlanPolicy Plan(QueryShape shape) => new(shape.PreferredStrategy);
}

public sealed class PaginationStrategyResolver : IPaginationStrategyResolver
{
    public string Select(PageRequest request, IReadOnlyList<PageChoice> compatibleStrategies)
    {
        if (compatibleStrategies.FirstOrDefault(s => s.Name == request.PreferredStrategy) is { } preferred)
            return preferred.Name;
        var first = compatibleStrategies.FirstOrDefault(c => c.Delivery.AllowAutomatic)
            ?? throw new NotSupportedException("No automatic page strategy supports this query.");
        if (first.Name is "ordered-seek" or "retained-results")
        {
            var target = StandardChoice(request);
            if (compatibleStrategies.Any(s => s.Delivery.AllowAutomatic && s.Name == target)) return target;
        }
        return first.Name;
    }

    // Resolve the same policy without building every delivery when only built-ins are registered.
    internal static string StandardChoice(PageRequest request)
    {
        if (!request.Shape.CanSeek || request.Shape.Consistency == PageConsistency.Stable) return "retained-results";
        if (request.PageNumber.HasValue)
            return request.CanPosition ? "positional" : request.HasDenseMatches ? "sparse-checkpoints" : "retained-results";
        if (request.Shape.Consistency == PageConsistency.Live) return "ordered-seek";
        return request.HasSelectiveAccess || request.Shape.Branches > 0 && !request.HasDenseMatches
            ? "retained-results" : "ordered-seek";
    }
}

internal sealed record PageServices(IQueryPlanner Planner, IQueryPlanCache Plans, IPageStrategy[] Strategies,
    IPaginationStrategyResolver Resolver, IPageWindowStore Windows, IQueryAccessScope? Scope)
{
    private static readonly IPageStrategy[] BuiltIns = [new OrderedSeekStrategy(), new RetainedResultStrategy(),
        new PositionalStrategy(), new OffsetStrategy(), new SparseCheckpointStrategy()];
    private static readonly IIndexPageStrategy[] IndexDefaults =
        [.. BuiltIns.OfType<IIndexPageStrategy>(), new NativeIndexStrategy()];
    internal IIndexPageStrategy[] IndexStrategies { get; private init; } = IndexDefaults;
    private PaginationRules[] Rules { get; init; } = [];
    internal static PageServices Default { get; } = new(new DefaultQueryPlanner(), new QueryPlanCache(),
        BuiltIns, new PaginationStrategyResolver(), new MemoryPageWindowStore(), null);

    internal static PageServices Resolve(IServiceProvider services, object? key)
    {
        T? Get<T>() where T : class => (key is null ? null : services.GetKeyedService<T>(key)) ?? services.GetService<T>();
        IEnumerable<T> Keyed<T>() where T : class =>
            key is null ? [] : services.GetKeyedServices<T>(key).Reverse();
        IEnumerable<T> Global<T>() where T : class => services.GetServices<T>().Reverse();
        // Keyed registrations win even when the local provider implements both capabilities.
        // Resolve a transient dual provider only once for this repository.
        var local = Keyed<IPageStrategy>().ToArray();
        var global = Global<IPageStrategy>().ToArray();
        var strategies = local.Length == 0 && global.Length == 0 ? BuiltIns :
            local.Concat(global).Concat(BuiltIns).DistinctBy(s => s.Name, StringComparer.Ordinal).ToArray();
        var indexes = Keyed<IIndexPageStrategy>().Concat(local.OfType<IIndexPageStrategy>())
            .Concat(Global<IIndexPageStrategy>()).Concat(global.OfType<IIndexPageStrategy>()).Concat(IndexDefaults)
            .DistinctBy(s => s.Name, StringComparer.Ordinal).ToArray();
        return new(Get<IQueryPlanner>() ?? Default.Planner, Get<IQueryPlanCache>() ?? Default.Plans, strategies,
            Get<IPaginationStrategyResolver>() ?? Default.Resolver, Get<IPageWindowStore>() ?? Default.Windows,
            Get<IQueryAccessScope>())
        {
            IndexStrategies = indexes,
            Rules = Keyed<PaginationRules>().Concat(Global<PaginationRules>()).ToArray()
        };
    }

    internal bool HasIndexRules(Type contract, PaginationRules? query)
    {
        if (query is { HasIndexRules: true }) return true;
        foreach (var settings in Rules)
            if (settings.HasIndexRules && (settings.Contract is null || settings.Contract == contract)) return true;
        return false;
    }

    internal StrategyRule Rule(Type contract, PaginationRules? query, StrategyTarget target)
    {
        if (query is not null && query.TryGet(target, out var result)) return result;
        foreach (var settings in Rules)
            if (settings.Contract == contract && settings.TryGet(target, out result)) return result;
        foreach (var settings in Rules)
            if (settings.Contract is null && settings.TryGet(target, out result)) return result;
        return default;
    }

    internal (PageChoice Choice, string Version, bool Fallback) Choose(PageRequest request, StrategyRule rule)
    {
        // A numbered request may have fallen back from seek to rank. A subsequent Next/Previous
        // call normally omits the number. Keep using the selected strategy for this window.
        if (request.Resuming)
        {
            var original = Array.Find(Strategies, s => s.Name == request.PreferredStrategy);
            if (original is null || Candidate(original) is not { } resumed ||
                rule.Required && original.GetType() != rule.Implementation)
                throw new QueryContinuationException(ContinuationFailure.Incompatible);
            return (resumed, original.Version, rule.Implementation is not null && original.GetType() != rule.Implementation);
        }

        // A required selection is a real override. Avoid planning unrelated providers,
        // including ones that access external state or build expensive cost estimates.
        IPageStrategy? configured = null;
        if (rule.Implementation is not null)
        {
            configured = Array.Find(Strategies, s => s.GetType() == rule.Implementation);
            if (configured is not null && Candidate(configured) is { } chosen)
                return (chosen, configured.Version, false);
            if (rule.Required)
                throw new NotSupportedException("The required combined page strategy is unavailable for this query.");
        }
        if (ReferenceEquals(Strategies, BuiltIns) && ReferenceEquals(Resolver, Default.Resolver))
        {
            var preferred = request.PreferredStrategy ?? PaginationStrategyResolver.StandardChoice(request);
            foreach (var strategy in BuiltIns)
                if (!ReferenceEquals(strategy, configured) && strategy.Name == preferred && Candidate(strategy) is { } standard)
                    return (standard, strategy.Version, rule.Implementation is not null);
        }

        var choices = new List<PageChoice>();
        foreach (var strategy in Strategies)
            if (!ReferenceEquals(strategy, configured) && Candidate(strategy) is { } candidate) choices.Add(candidate);

        if (choices.Count == 0) throw new NotSupportedException("No compatible strategy supports this query and consistency.");
        var selected = Resolver.Select(request, choices.AsReadOnly());
        var choice = choices.FirstOrDefault(c => c.Name == selected)
            ?? throw new NotSupportedException("The requested page strategy is unavailable or incompatible.");
        var provider = Strategies.First(s => s.Name == selected);
        return (choice, provider.Version, rule.Implementation is not null);

        PageChoice? Candidate(IPageStrategy strategy)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(strategy.Name);
            if (strategy.Plan(request) is not { } plan) return null;
            if (plan.MaximumItems < 1 || plan.MaximumItems > request.PageSize || !Enum.IsDefined(plan.Traversal)
                || plan.Traversal == PageTraversal.SparseCheckpoints && plan.CheckpointStride is < 2 or > 65536
                || plan.Partitioner is not null && plan.Traversal != PageTraversal.RetainedResults)
                throw new InvalidOperationException("Invalid delivery limit or traversal from page strategy.");
            if (!Compatible(request, plan.Traversal) || request.PageNumber.HasValue && plan.MaximumItems != request.PageSize)
                return null;
            return new(strategy.Name, plan);
        }
    }

    private static bool Compatible(PageRequest request, PageTraversal traversal) => traversal switch
    {
        PageTraversal.RetainedResults => request.Shape.Consistency != PageConsistency.Live,
        PageTraversal.SparseCheckpoints => request.Shape.Consistency != PageConsistency.Live && request.CanCheckpoint,
        PageTraversal.OrderedSeek => request.Shape.Consistency != PageConsistency.Stable && request.Shape.CanSeek &&
            request.PageNumber is null,
        PageTraversal.Positional => request.Shape.Consistency != PageConsistency.Stable && request.CanPosition,
        PageTraversal.Offset => request.Shape.Consistency != PageConsistency.Stable && request.Shape.CanSeek,
        _ => false
    };
}
