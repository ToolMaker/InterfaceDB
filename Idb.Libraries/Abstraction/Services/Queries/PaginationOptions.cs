// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Reflection;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Repositories;

/// <summary>Configure a strategy choice for one target. Rules are snapshotted when configuration returns.</summary>
public sealed class PaginationRule<TStrategy> where TStrategy : class
{
    private readonly Action<StrategyRule> _set;
    internal PaginationRule(Action<StrategyRule> set) => _set = set;

    /// <summary>Let the planner choose, even if a broader registration specifies a strategy.</summary>
    public void Auto() => _set(default);
    /// <summary>Use this implementation if compatible. Otherwise choose a valid fallback.</summary>
    public void Prefer<T>() where T : TStrategy => _set(new(typeof(T), false));
    /// <summary>Require this implementation. Fail before returning results when unavailable.</summary>
    public void Use<T>() where T : TStrategy => _set(new(typeof(T), true));
}

/// <summary>Defaults for physical indexes and for the independent, final application page.</summary>
public class PaginationOptions
{
    private readonly Dictionary<StrategyTarget, StrategyRule> _rules = new();
    internal PaginationOptions() { }

    public PaginationRule<IPageStrategy> CombinedResults() => new(rule => _rules[StrategyTarget.Combined] = rule);
    public PaginationRule<IIndexPageStrategy> Indexes() => new(rule => _rules[default] = rule);
    public PaginationRule<IIndexPageStrategy> Index(SearchIndexMode mode) => For(null, mode);

    internal PaginationRule<IIndexPageStrategy> For(PropertyInfo? property, SearchIndexMode mode)
    {
        if (mode == 0 || ((int)mode & ((int)mode - 1)) != 0 ||
            (mode & (SearchIndexMode.All | SearchIndexMode.FullText | SearchIndexMode.Vector)) == 0)
            throw new ArgumentException("Choose one index mode.", nameof(mode));
        return new(rule => _rules[new(property, mode)] = rule);
    }

    internal PaginationRules Snapshot(Type? contract) => new(contract, new(_rules));
}

/// <summary>Configuration for a contract or a single query. An index is a property and one declared mode.</summary>
public sealed class PaginationOptions<T> : PaginationOptions where T : class
{
    private readonly Func<PropertyInfo, PropertyInfo>? _map;
    internal PaginationOptions(Func<PropertyInfo, PropertyInfo>? map = null) => _map = map;

    public PaginationRule<IIndexPageStrategy> Index<TValue>(Expression<Func<T, TValue>> property, SearchIndexMode mode)
    {
        ArgumentNullException.ThrowIfNull(property);
        if (property.Body is not MemberExpression { Member: PropertyInfo field } access ||
            access.Expression != property.Parameters[0])
            throw new ArgumentException("Choose a direct indexed property.", nameof(property));
        var target = _map?.Invoke(field) ?? field;
        var owner = _map is null ? typeof(T) : target.DeclaringType!;
        if (!SearchIndexDiscovery.Discover(owner).Any(d => d.Accessors.Count == 1 &&
            d.Accessors[0].Equals(target) && (d.Mode & mode) != 0))
            throw new ArgumentException("The property does not declare the requested index mode.", nameof(property));
        return For(target, mode);
    }

    internal static PaginationRules? Bind(Action<PaginationOptions<T>>? configure, Func<PropertyInfo, PropertyInfo>? map = null)
    {
        if (configure is null) return null;
        var options = new PaginationOptions<T>(map);
        configure(options);
        return options.Snapshot(null);
    }
}

/// <summary>Register rules at the composition root. A repository key isolates settings for one database.</summary>
public static class PaginationRegistration
{
    public static IServiceCollection ConfigurePagination(this IServiceCollection services,
        Action<PaginationOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new PaginationOptions();
        configure(options);
        return services.AddSingleton(options.Snapshot(null));
    }

    public static IServiceCollection ConfigurePagination<T>(this IServiceCollection services,
        Action<PaginationOptions<T>> configure) where T : class =>
        ConfigurePagination(services, null, configure);

    public static IServiceCollection ConfigurePagination<T>(this IServiceCollection services, object? key,
        Action<PaginationOptions<T>> configure) where T : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new PaginationOptions<T>();
        configure(options);
        var rules = options.Snapshot(typeof(T));
        return key is null ? services.AddSingleton(rules) : services.AddKeyedSingleton(key, rules);
    }
}

internal readonly record struct StrategyRule(Type? Implementation, bool Required);
internal readonly record struct StrategyTarget(PropertyInfo? Property, SearchIndexMode Mode, bool Final = false)
{
    internal static readonly StrategyTarget Combined = new(null, default, true);
}

internal sealed record PaginationRules(Type? Contract, Dictionary<StrategyTarget, StrategyRule> Rules)
{
    internal bool HasIndexRules { get; } = Rules.Keys.Any(target => !target.Final);

    internal bool TryGet(StrategyTarget target, out StrategyRule rule)
    {
        if (Rules.TryGetValue(target, out rule)) return true;
        if (target.Final) return false;
        return Rules.TryGetValue(new(null, target.Mode), out rule) || Rules.TryGetValue(default, out rule);
    }
}
