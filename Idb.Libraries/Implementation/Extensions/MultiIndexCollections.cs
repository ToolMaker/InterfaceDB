// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Repositories;

public static partial class MultiIndexExtensions
{
    /// <summary>
    /// Read the response once in combined order. An entity survives if any of its matches
    /// remains after inclusion and exclusion. This never refills or reranks the page.
    /// </summary>
    public static async ValueTask<List<T>> ToSingleCollectionAsync<T>(this IAsyncMultiIndexEnumerable<T> results,
        SearchIndexMode? include = null, SearchIndexMode exclude = default, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(results);
        var modes = SelectModes(include, exclude);
        cancellationToken.ThrowIfCancellationRequested();
        var entities = new List<T>();
        await foreach (var row in results.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Keep(row, modes)) entities.Add(row.Entity);
        }
        return entities;
    }

    public static ValueTask<List<T>> ToSingleCollectionAsync<T>(this IAsyncMultiIndexEnumerable<T> results,
        CancellationToken token) => results.ToSingleCollectionAsync(cancellationToken: token);

    /// <summary>Key the selected entities by their unique physical record keys using ordinal equality.</summary>
    public static ValueTask<Dictionary<string, T>> ToDictionaryAsync<T>(this IAsyncMultiIndexEnumerable<T> results,
        SearchIndexMode? include = null, SearchIndexMode exclude = default, CancellationToken cancellationToken = default)
        where T : class, IStoredContract<T> =>
        ToDictionaryAsync<T, string>(results, RecordKey<T>, StringComparer.Ordinal, include, exclude, cancellationToken);

    public static ValueTask<Dictionary<string, T>> ToDictionaryAsync<T>(this IAsyncMultiIndexEnumerable<T> results,
        CancellationToken token) where T : class, IStoredContract<T> => results.ToDictionaryAsync(cancellationToken: token);

    /// <summary>
    /// Select one unique key per included entity. Duplicate keys fail instead of dropping a match.
    /// The selector runs on the client after filtering and may open a lazy field.
    /// </summary>
    public static async ValueTask<Dictionary<TKey, T>> ToDictionaryAsync<T, TKey>(
        this IAsyncMultiIndexEnumerable<T> results, Func<T, TKey> keySelector,
        IEqualityComparer<TKey>? comparer = null, SearchIndexMode? include = null,
        SearchIndexMode exclude = default, CancellationToken cancellationToken = default) where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(keySelector);
        var modes = SelectModes(include, exclude);
        cancellationToken.ThrowIfCancellationRequested();
        var entities = new Dictionary<TKey, T>(comparer);
        await foreach (var row in results.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Keep(row, modes)) Insert(entities, row.Entity, keySelector);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return entities;
    }

    public static ValueTask<Dictionary<TKey, T>> ToDictionaryAsync<T, TKey>(
        this IAsyncMultiIndexEnumerable<T> results, Func<T, TKey> keySelector, CancellationToken token)
        where TKey : notnull => ToDictionaryAsync<T, TKey>(results, keySelector, cancellationToken: token);

    /// <summary>Project an already grouped response locally without enumerating the query again.</summary>
    public static List<T> ToSingleCollection<T>(this MultiIndexGroups<T> groups,
        SearchIndexMode? include = null, SearchIndexMode exclude = default)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var rows = new Selection<T>(groups, SelectModes(include, exclude));
        var entities = new List<T>(rows.Capacity);
        for (int i = 0; i < rows.Length; i++)
            if (rows.Includes(i)) entities.Add(rows.Entity(i));
        return entities;
    }

    /// <summary>Use the physical key of each included record without making another query.</summary>
    public static Dictionary<string, T> ToDictionary<T>(this MultiIndexGroups<T> groups,
        SearchIndexMode? include = null, SearchIndexMode exclude = default)
        where T : class, IStoredContract<T> =>
        groups.ToDictionary(RecordKey<T>, StringComparer.Ordinal, include, exclude);

    /// <summary>Build a unique-key lookup from the already grouped page in one pass.</summary>
    public static Dictionary<TKey, T> ToDictionary<T, TKey>(this MultiIndexGroups<T> groups,
        Func<T, TKey> keySelector, IEqualityComparer<TKey>? comparer = null,
        SearchIndexMode? include = null, SearchIndexMode exclude = default) where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(keySelector);
        var rows = new Selection<T>(groups, SelectModes(include, exclude));
        var entities = new Dictionary<TKey, T>(rows.Capacity, comparer);
        for (int i = 0; i < rows.Length; i++)
            if (rows.Includes(i)) Insert(entities, rows.Entity(i), keySelector);
        return entities;
    }

    /// <summary>Filter the current combined page in memory. Each included entity occurs once in combined order.</summary>
    public static List<T> ToSingleCollection<T>(this IMultiIndexPage<T> page,
        SearchIndexMode? include = null, SearchIndexMode exclude = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        var rows = new PageSelection<T>(page, SelectModes(include, exclude));
        var entities = new List<T>(rows.Capacity);
        for (int i = 0; i < rows.Length; i++)
            if (rows.Includes(i)) entities.Add(page.Combined[i]);
        return entities;
    }

    /// <summary>Key selected members of this page by a unique application key. No index or repository is consulted.</summary>
    public static Dictionary<TKey, T> ToDictionary<T, TKey>(this IMultiIndexPage<T> page,
        Func<T, TKey> keySelector, IEqualityComparer<TKey>? comparer = null, SearchIndexMode? include = null,
        SearchIndexMode exclude = default) where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(keySelector);
        var rows = new PageSelection<T>(page, SelectModes(include, exclude));
        var entities = new Dictionary<TKey, T>(rows.Capacity, comparer);
        for (int i = 0; i < rows.Length; i++)
            if (rows.Includes(i)) Insert(entities, page.Combined[i], keySelector);
        return entities;
    }

    private readonly struct PageSelection<T>(IMultiIndexPage<T> page, SearchIndexMode modes)
    {
        private readonly IPageMatchModes? _membership = page as IPageMatchModes;
        internal int Length => modes == 0 ? 0 : page.Combined.Count;
        internal int Capacity => modes switch
        {
            SearchIndexMode.Exact => page.Exact.Count,
            SearchIndexMode.FullText => page.FullText.Count,
            SearchIndexMode.Vector => page.Vector.Count,
            _ => Length
        };
        internal bool Includes(int i) => modes == ResponseModes || (_membership is null
            ? Matches(page.Evidence[i].Matches, modes) : (_membership.Modes(i) & modes) != 0);
    }

    // Membership is already unique by physical ID. Never concatenate groups or run Distinct on entities.
    private const SearchIndexMode ResponseModes = SearchIndexMode.Exact | SearchIndexMode.FullText | SearchIndexMode.Vector;

    private static SearchIndexMode SelectModes(SearchIndexMode? include, SearchIndexMode exclude)
    {
        var selected = include ?? ResponseModes;
        if ((selected & ~ResponseModes) != 0) throw InvalidMode(nameof(include));
        if ((exclude & ~ResponseModes) != 0) throw InvalidMode(nameof(exclude));
        return selected & ~exclude;

        static ArgumentOutOfRangeException InvalidMode(string parameter) =>
            new(parameter, "Select Exact, FullText, Vector or a combination. Omit include for all response modes.");
    }

    // Grouping already visits each match. Store one byte of membership per row in
    // combined order. The vector view may subsequently be sorted independently.
    private sealed class CombinedPage<T> : IReadOnlyList<IMultiIndexResult<T>>
    {
        private readonly List<IMultiIndexResult<T>> _rows = [];
        private readonly List<byte> _modes = [];
        private int _onlyExact, _onlyText, _onlyVector;

        public int Count => _rows.Count;
        public IMultiIndexResult<T> this[int index] => _rows[index];
        public IEnumerator<IMultiIndexResult<T>> GetEnumerator() => _rows.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        internal void Append(IMultiIndexResult<T> row, SearchIndexMode modes)
        {
            _rows.Add(row);
            _modes.Add((byte)modes);
            switch (modes)
            {
                case SearchIndexMode.Exact: _onlyExact++; break;
                case SearchIndexMode.FullText: _onlyText++; break;
                case SearchIndexMode.Vector: _onlyVector++; break;
            }
        }

        internal bool Keeps(int index, SearchIndexMode modes) => (_modes[index] & (int)modes) != 0;

        // When two modes are selected, only rows exclusive to the third drop out.
        internal int? PairCount(SearchIndexMode modes) => (ResponseModes ^ modes) switch
        {
            SearchIndexMode.Exact => Count - _onlyExact,
            SearchIndexMode.FullText => Count - _onlyText,
            SearchIndexMode.Vector => Count - _onlyVector,
            _ => null
        };
    }

    private readonly struct Selection<T>(MultiIndexGroups<T> groups, SearchIndexMode modes)
    {
        // Providers can also construct a group from an ordinary list. In that case
        // evaluate its evidence directly using the same rule as the stream.
        private readonly CombinedPage<T>? _page = groups.Combined as CombinedPage<T>;
        internal int Capacity => Estimate(groups, _page, modes);
        internal int Length { get; } = modes == 0 ? 0 : groups.Combined.Count;
        internal bool Includes(int index) => modes == ResponseModes ||
            (_page?.Keeps(index, modes) ?? Keep(groups.Combined[index], modes));
        internal T Entity(int index) => (_page is null ? groups.Combined[index] : _page[index]).Entity;
    }

    // Use only known sizes. A requested query limit can be much larger than the actual result.
    private static int Estimate<T>(MultiIndexGroups<T> groups, CombinedPage<T>? page, SearchIndexMode modes)
    {
        if (modes == ResponseModes) return groups.Combined.Count;
        if (page?.PairCount(modes) is { } count) return count;
        int bound = 0;
        if ((modes & SearchIndexMode.Exact) != 0) bound += groups.Exact.Count;
        if ((modes & SearchIndexMode.FullText) != 0) bound += groups.FullText.Count;
        if ((modes & SearchIndexMode.Vector) != 0) bound += groups.Vector.Count;
        return Math.Min(bound, groups.Combined.Count);
    }

    private static bool Keep<T>(IMultiIndexResult<T> row, SearchIndexMode modes)
    {
        if (modes == ResponseModes) return true;
        if (modes == 0) return false;
        return Matches(row.Matches, modes);
    }

    private static bool Matches(IReadOnlyList<IndexMatch> matches, SearchIndexMode modes)
    {
        for (int i = 0; i < matches.Count; i++)
            if ((matches[i].Mode & modes) != 0) return true;
        return false;
    }

    private static string RecordKey<T>(T entity) where T : class, IStoredContract<T> =>
        entity.Envelope?.EnvelopeCacheKey is { Length: > 0 } key ? key
            : throw new InvalidDataException("The result has no physical record key. Specify a key selector.");

    private static void Insert<T, TKey>(Dictionary<TKey, T> entities, T entity, Func<T, TKey> keySelector)
        where TKey : notnull
    {
        if (!entities.TryAdd(keySelector(entity), entity))
            throw new ArgumentException("Two results share the selected key. Choose a unique key or use the physical key.", nameof(keySelector));
    }
}
