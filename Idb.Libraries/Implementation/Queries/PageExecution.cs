// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Repositories;

// A request alone owns these counters. A cached plan never retains a request, a token or its results.
internal sealed class PageExecution(QueryExecutionPlan plan, PageDelivery delivery,
    OrderedIndexEntry? after)
{
    internal QueryExecutionPlan Plan => plan;
    internal System.Linq.Expressions.LambdaExpression? RuntimeFilter { get; init; }
    internal PageDelivery Delivery => delivery;
    internal OrderedIndexEntry? After => after;
    internal OrderedIndexEntry? Boundary { get; set; }
    internal OrderedIndexEntry? First { get; set; }
    internal required PageInputs Inputs { get; init; }
    internal List<(OrderField[] Fields, bool Ranked)>? RequiredLayouts { get; set; }
    internal WordTerm[]? SingleWordTerms { get; init; }
    // For a custom partition the bookmark position is a zero-based page ordinal.
    // Otherwise it is the requested number of matching rows to skip.
    internal int Start { get; init; }
    internal int[]? PageEnds { get; private set; }
    internal int NextPosition(int delivered) => checked(Start + (PageEnds is null ? delivered : 1));
    internal int PreviousPosition => Math.Max(0, Start - (PageEnds is null ? delivery.MaximumItems : 1));
    internal bool Backwards { get; init; }
    internal bool HasPrevious { get; set; }
    internal bool NeedsWindow => HasMore || HasPrevious;
    internal bool CombinedFallback { get; init; }
    internal PageCheckpoints? Checkpoints { get; set; }
    internal long Skipped;
    internal IndexHit[]? Selected { get; private set; }
    internal PageView? View { get; set; }
    internal bool CanReplanAfterRepair { get; init; }
    internal bool ReplanAfterRepair { get; set; }
    internal VectorPrecision? Precision { get; set; }
    internal bool HasMore { get; set; }
    internal bool UsedPostings { get; set; }
    internal long Keys, Rows, Candidates, ModelCalls, QueryCalls, Decoded, Distances, RankerCalls, Hydrated, Frames, Bytes, Built;
    internal long TemplateHits, TemplateMisses, TemplateCompilations, TemplateEvictions;
    internal string? Location;

    internal IReadOnlyList<IndexHit> Retain(IndexHit[] hits, CancellationToken token)
    {
        Selected = hits;
        var ends = delivery.Partitioner is { } partitioner ? Partition(partitioner, hits, token) : null;
        var (start, count) = Slice(hits.Length, ends);
        return start == 0 && !HasMore ? hits : new ArraySegment<IndexHit>(hits, start, count);
    }

    internal (int Start, int Count) Slice(int length, int[]? ends)
    {
        PageEnds = ends;
        int start, count;
        if (ends is null)
        {
            start = Math.Min(Start, length);
            count = Math.Min(delivery.MaximumItems, length - start);
        }
        else
        {
            if (Start >= ends.Length) return (length, 0);
            start = Start == 0 ? 0 : ends[Start - 1];
            count = ends[Start] - start;
        }
        HasMore = start + count < length;
        HasPrevious = start > 0 && count > 0;
        return (start, count);
    }

    private int[] Partition(ICombinedPagePartitioner partitioner, IndexHit[] hits, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // This optional extension sees match evidence only. Never expose identities, revisions,
        // mutable provider buffers, the result window or the application entities.
        var evidence = new PageEvidence[hits.Length];
        for (int i = 0; i < hits.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            evidence[i] = new(hits[i].Matches, hits[i].Rank, hits[i].Score);
        }
        var lengths = partitioner.GetPageSizes(Array.AsReadOnly(evidence), delivery.MaximumItems, token)
            ?? throw new InvalidDataException("Missing combined page sizes.");
        var ends = new List<int>();
        int covered = 0;
        foreach (int length in lengths)
        {
            token.ThrowIfCancellationRequested();
            if (length < 1 || length > delivery.MaximumItems || length > hits.Length - covered)
                throw new InvalidDataException("A combined page size is outside the allowed result range.");
            covered += length;
            ends.Add(covered);
        }
        token.ThrowIfCancellationRequested();
        if (covered != hits.Length) throw new InvalidDataException("The combined pages must cover the entire result.");
        return ends.ToArray();
    }

    // Revision information comes from the same authorized snapshot, before the lease is released.
    internal void BindRevisions(Func<string, long> revision)
    {
        if (Selected is not { } hits || !NeedsWindow) return;
        for (int i = 0; i < hits.Length; i++)
        {
            var value = revision(hits[i].Key);
            if (value <= 0) throw new InvalidDataException("An authorized result has no committed revision.");
            hits[i].Revision = value;
        }
    }

    internal void CheckBudget(long count, int limit)
    {
        if (count > limit) throw new QueryBudgetExceededException("The candidate budget was exhausted. Narrow the search.");
    }
}

internal interface IPageViewSource
{
    bool HasOrderedView { get; }
    PageView CurrentView();
}

internal static class PageMeasurement
{
    private static readonly AsyncLocal<PageExecution?> Active = new();
    internal static PageExecution? Current => Active.Value;
    internal static Scope Begin(PageExecution request)
    {
        var previous = Active.Value;
        Active.Value = request;
        return new Scope(previous);
    }
    internal readonly struct Scope(PageExecution? previous) : IDisposable
    {
        public void Dispose() => Active.Value = previous;
    }
}
