// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories;

namespace InterfaceDB.Engine.Indexes;

internal sealed partial class SearchIndexStore<TContract> where TContract : class
{
    // All borrowed postings share the layout's read lock. No callback, object access or model
    // execution is needed to decide membership. Build evidence only for the delivered rows.
    private Func<string, bool>[]? MatchProbes(MultiIndexQuery<TContract> query, IReadOnlySet<string>? allowed,
        CancellationToken token)
    {
        if (query.Clauses.Length == 0) return null;
        var probes = new Func<string, bool>[query.Clauses.Length];
        var page = query.Execution!;
        foreach (var clause in query.Clauses)
        {
            var route = page.Inputs.Match(clause.Ordinal);
            Func<string,bool> probe;
            if (clause.Mode == SearchIndexMode.FullText)
            {
                if (route is not null) route.Batches++;
                var words = Column(clause.Property)!.Words!;
                var terms = page.SingleWordTerms ?? WordAnalyzer.Parse((string)clause.Value, token);
                probe = route?.Access == IndexPageAccess.RetainedResults
                    ? words.Match(terms, clause.Match, query.MaximumCandidates, token, allowed, paged: true).Contains
                    : words.Probe(terms, clause.Match, query.MaximumCandidates, token, allowed);
            }
            else if (clause.Mode == SearchIndexMode.Exact)
            {
                if (route is { Access: not IndexPageAccess.RetainedResults })
                    probe = ReadInput(route, page, query.MaximumCandidates, allowed, token).Contains;
                else
                {
                    if (route is not null) route.Batches++;
                    var index = _indexes[clause.Property];
                    if (!index.TryNormalizeValue(SearchScalarValues.NormalizeValue(clause.Value)!, out var value))
                        throw new ArgumentException("Incompatible exact query value.");
                    probe = index.BorrowExact(value) is { } hits ? hits.Contains : static _ => false;
                }
            }
            else throw new NotSupportedException("Global nearest selection cannot be resolved by membership.");
            probes[clause.Ordinal] = probe;
        }
        return probes;
    }

    private static IndexHit OrderedHit(string key, IndexClause[] clauses, int mask)
    {
        if (mask == 0) return new(key, []);
        var matches = new List<IndexMatch>(System.Numerics.BitOperations.PopCount((uint)mask));
        foreach (var clause in clauses)
            if ((mask & (1 << clause.Ordinal)) != 0) matches.Add(new(clause.Ordinal, clause.Property, clause.Mode));
        return new(key, matches.AsReadOnly());
    }

    private HashSet<string> ReadWordsInOrder(FullTextIndex words, WordTerm[] terms, WordMatch mode,
        int maximum, PageExecution page, CancellationToken token, IReadOnlySet<string>? allowed)
    {
        var probe = words.Probe(terms, mode, maximum, token, allowed);
        var layout = FindOrder([]) ?? throw new QueryContinuationException(ContinuationFailure.Stale);
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in layout.Index.SeekAfter(null))
        {
            token.ThrowIfCancellationRequested();
            page.Keys++;
            if ((allowed is null || allowed.Contains(entry.Key)) && probe(entry.Key) && result.Add(entry.Key))
                page.CheckBudget(result.Count, maximum);
        }
        return result;
    }
}
