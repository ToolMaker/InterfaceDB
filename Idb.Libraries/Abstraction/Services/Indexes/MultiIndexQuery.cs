// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Reflection;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;

namespace InterfaceDB.Engine.Indexes;

/// <summary>
/// An immutable, bounded union of explicit search clauses. Where applies to every
/// branch, before nearest-neighbour selection. Offset and Limit apply to the union.
/// </summary>
public sealed record MultiIndexQuery<T> where T : class
{
    public SearchIndexMode RequestedIndexes => Clauses.Aggregate(SearchIndexMode.Default, (m, c) => m | c.Mode);
    internal IndexClause[] Clauses { get; private init; } = [];
    internal Expression<Func<T, bool>>? Filter { get; private init; }
    private bool FilterBound { get; init; }
    internal PageExecution? Execution { get; init; }
    internal QueryExecutionPlan? DirectPlan { get; init; }
    internal QueryExecutionPlan? Plan => Execution?.Plan ?? DirectPlan;
    internal bool AllowApproximate { get; init; }
    public int MaximumCandidates { get; init; } = 10_000;
    public int Limit { get; init; } = 100;
    public int Offset { get; init; }

    internal Expression<Func<T, bool>>? BoundFilter => Filter is null || FilterBound || Plan is not null
        ? Filter : SearchFilterValues.Bind(Filter);

    internal MultiIndexQuery<T> BindFilter() => Filter is null || FilterBound || Plan is not null
        ? this : this with { Filter = BoundFilter, FilterBound = true };

    public MultiIndexQuery<T> Where(Expression<Func<T, bool>> predicate)
    {
        SearchIndexMetadata.ValidateFilter<T, T>(predicate);
        if (Filter is not null) throw new InvalidOperationException("Combine required conditions into one predicate.");
        return this with { Filter = predicate };
    }

    public MultiIndexQuery<T> Exact<TValue>(Expression<Func<T, TValue>> property, TValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Add(property, SearchIndexMode.Exact, value, default, 0);
    }

    public MultiIndexQuery<T> FullText(Expression<Func<T, string?>> property, string text, WordMatch match = WordMatch.All)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (!Enum.IsDefined(match)) throw new ArgumentOutOfRangeException(nameof(match));
        return Add(property, SearchIndexMode.FullText, text, match, 0);
    }

    public MultiIndexQuery<T> Vector(Expression<Func<T, string?>> property, string text, int nearest = 10)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (nearest is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(nearest));
        return Add(property, SearchIndexMode.Vector, text, default, nearest);
    }

    internal MultiIndexQuery<T> Add(LambdaExpression property, SearchIndexMode mode, object value, WordMatch match, int nearest)
    {
        ArgumentNullException.ThrowIfNull(property);
        if (Clauses.Length >= 16) throw new ArgumentException("A search accepts up to 16 clauses.");
        if (property.Body is not MemberExpression { Member: PropertyInfo member } access ||
            access.Expression != property.Parameters[0])
            throw new ArgumentException("Select one direct indexed contract property.", nameof(property));
        if (!SearchIndexDiscovery.Discover(typeof(T)).Any(d => d.Accessors.Count == 1 &&
            d.Accessors[0].Equals(member) && (d.Mode & mode) != 0))
            throw new ArgumentException($"Property '{member.Name}' has no {mode} index on '{typeof(T).Name}'.", nameof(property));
        return this with { Clauses = [.. Clauses, new(Clauses.Length, member.Name, mode, value, match, nearest)] };
    }

    /// <summary>
    /// For repository implementations. Validate the request and return the ordered clauses together
    /// with the mandatory filter. Apply it to every authorized branch before top-K and paging.
    /// The filter and clause values may contain sensitive text. Keep them out of diagnostic output.
    /// </summary>
    public IReadOnlyList<IndexClause> GetClauses(out Expression<Func<T, bool>>? requiredFilter)
    {
        Validate();
        requiredFilter = Filter;
        return Array.AsReadOnly(Clauses);
    }

    /// <summary>Attach a provider's execution plan to its deferred, authorized result stream.</summary>
    public IAsyncMultiIndexEnumerable<T> AsStream(string plan, IAsyncEnumerable<IMultiIndexResult<T>> rows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(plan);
        ArgumentNullException.ThrowIfNull(rows);
        Validate();
        return new MultiIndexStream<T>(RequestedIndexes, plan, rows);
    }

    internal void Validate()
    {
        if (Clauses.Length == 0 && Execution is null) throw new ArgumentException("Specify at least one indexed search clause.");
        if (MaximumCandidates is < 1 or > 1_000_000 || Limit < 1 || (Limit > 10_000 && Execution is null) || Offset < 0 ||
            Offset > MaximumCandidates - Limit || Clauses.Any(c => c.Nearest > MaximumCandidates))
            throw new ArgumentOutOfRangeException(nameof(MaximumCandidates), "Invalid candidate or page bounds.");
        if (Filter is not null) SearchIndexMetadata.ValidateFilter<T, T>(Filter);
    }

    public override string ToString() => $"Indexed search ({Clauses.Length} clauses)";
}

/// <summary>
/// A zero-based search clause. Value is the exact scalar or the requested text.
/// Match applies to full text and Nearest to vectors. The display name omits the search value.
/// </summary>
public sealed record IndexClause(int Ordinal, string Property, SearchIndexMode Mode, object Value, WordMatch Match, int Nearest)
{
    public override string ToString() => $"{Mode} on {Property}";
}
