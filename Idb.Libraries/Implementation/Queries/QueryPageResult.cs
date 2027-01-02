// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Repositories;

internal readonly record struct PageContent<T>(IReadOnlyList<T> Items, IReadOnlyList<PageEvidence> Evidence)
{
    internal static PageContent<T> From(IReadOnlyList<IMultiIndexResult<T>> rows)
    {
        var items = new T[rows.Count];
        var evidence = new PageEvidence[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            items[i] = row.Entity;
            evidence[i] = new(row.Matches, row.Rank, row.Score);
        }
        return new(Array.AsReadOnly(items), Array.AsReadOnly(evidence));
    }
}

internal class QueryPageResult<T> : IPage<T>
{
    public IReadOnlyList<T> Items { get; }
    public IReadOnlyList<PageEvidence> Evidence { get; }
    public string? NextToken { get; }
    public string? PreviousToken { get; }
    public QueryPageDiagnostics Diagnostics { get; }

    internal QueryPageResult(PageContent<T> content, string? next, QueryPageDiagnostics diagnostics,
        string? previous = null)
    {
        Items = content.Items;
        Evidence = content.Evidence;
        NextToken = next;
        PreviousToken = previous;
        Diagnostics = diagnostics;
    }
}

// Reuse the grouping pass when the application filters a page more than once.
internal interface IPageMatchModes
{
    SearchIndexMode Modes(int position);
}

internal sealed class MultiIndexPage<T> : QueryPageResult<T>, IMultiIndexPage<T>, IPageMatchModes
{
    public IReadOnlyList<T> Combined => Items;
    public IReadOnlyList<T> Exact { get; }
    public IReadOnlyList<T> FullText { get; }
    public IReadOnlyList<T> Vector { get; }
    private readonly IReadOnlyList<T>[] _branches;
    private readonly byte[] _modes;
    SearchIndexMode IPageMatchModes.Modes(int position) => (SearchIndexMode)_modes[position];
    public IReadOnlyList<T> Branch(int ordinal) => (uint)ordinal < _branches.Length
        ? _branches[ordinal] : throw new ArgumentOutOfRangeException(nameof(ordinal));

    internal MultiIndexPage(PageContent<T> content, string? next, QueryPageDiagnostics diagnostics,
        int branchCount, string? previous = null) : base(content, next, diagnostics, previous)
    {
        _modes = new byte[Items.Count];
        if (branchCount == 1 && SharedBranch() is { } mode)
        {
            _branches = [Items];
            Exact = mode == SearchIndexMode.Exact ? Items : [];
            FullText = mode == SearchIndexMode.FullText ? Items : [];
            Vector = mode == SearchIndexMode.Vector ? Items : [];
            return;
        }
        var branches = new List<(int Rank, T Entity)>?[branchCount];
        var exact = new List<T>();
        var words = new List<T>();
        var vectors = new List<(int Clause, int Rank, T Entity)>();
        for (int i = 0; i < Items.Count; i++)
        {
            var found = SearchIndexMode.Default;
            foreach (var match in Evidence[i].Matches)
            {
                var entity = Items[i];
                (branches[match.Clause] ??= []).Add((match.NativeRank ?? 0, entity));
                if ((found & match.Mode) != 0) continue;
                found |= match.Mode;
                switch (match.Mode)
                {
                    case SearchIndexMode.Exact: exact.Add(entity); break;
                    case SearchIndexMode.FullText: words.Add(entity); break;
                    case SearchIndexMode.Vector: vectors.Add((match.Clause, match.NativeRank!.Value, entity)); break;
                }
            }
            _modes[i] = (byte)found;
        }
        _branches = new IReadOnlyList<T>[branchCount];
        for (int i = 0; i < branches.Length; i++)
        {
            var matches = branches[i];
            if (matches is null) { _branches[i] = []; continue; }
            if (matches[0].Rank != 0) matches.Sort(static (x, y) => x.Rank.CompareTo(y.Rank));
            _branches[i] = matches.ConvertAll(static p => p.Entity).AsReadOnly();
        }
        Exact = exact.AsReadOnly();
        FullText = words.AsReadOnly();
        vectors.Sort(static (a, b) => a.Clause == b.Clause ? a.Rank.CompareTo(b.Rank) : a.Clause.CompareTo(b.Clause));
        Vector = vectors.ConvertAll(static p => p.Entity).AsReadOnly();
    }

    // Alias the immutable page only if membership and ordering are identical.
    // An aggregate ranker or an explicit sort can change vector order.
    private SearchIndexMode? SharedBranch()
    {
        var mode = SearchIndexMode.Default;
        int rank = 0;
        for (int i = 0; i < Evidence.Count; i++)
        {
            var matches = Evidence[i].Matches;
            if (matches.Count != 1 || matches[0].Clause != 0) return null;
            var match = matches[0];
            if (i != 0 && match.Mode != mode) return null;
            mode = match.Mode;
            if (mode == SearchIndexMode.Vector)
            {
                if (match.NativeRank is not { } next || next <= rank) return null;
                rank = next;
            }
            _modes[i] = (byte)mode;
        }
        return mode;
    }
}
