// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Repositories;

namespace InterfaceDB.Engine.Indexes;

internal sealed partial class SearchIndexStore<TContract> where TContract : class
{
    private sealed class EligibleVectors(Dictionary<string, SearchScalarRow> rows, int slot) : IVectorCandidates
    {
        public int UpperBound => rows.Count;
        public bool TryGetVector(string key, out ReadOnlyMemory<float> vector)
        {
            if (rows.TryGetValue(key, out var row) && row.Document(slot)?.Vector is { } coordinates)
            {
                vector = coordinates;
                return true;
            }
            vector = default;
            return false;
        }

        public IEnumerator<VectorCandidate> GetEnumerator()
        {
            foreach (var (key, row) in rows)
                if (row.Document(slot)?.Vector is { } coordinates) yield return new(key, coordinates);
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // Consume one cursor over a fixed eligible top-k. A batch is never an independent nearest query.
    private static VectorSelection ReadVectorCursor(IVectorIndex index, EligibleVectors candidates, float[] query,
        int nearest, CancellationToken token, IndexRoute route)
    {
        if (index is not IPagedVectorIndex paged)
            throw new NotSupportedException("The vector provider does not implement its advertised cursor.");
        using var cursor = paged.OpenCursor(candidates, query, nearest, token)
            ?? throw new InvalidDataException("The vector provider supplied no cursor.");
        var neighbours = new List<VectorNeighbour>(Math.Min(nearest, candidates.UpperBound));
        while (neighbours.Count < nearest)
        {
            token.ThrowIfCancellationRequested();
            int take = Math.Min(nearest - neighbours.Count, route.BatchSize);
            var batch = cursor.Read(take, token);
            if (batch is null || batch.Count > take) throw new InvalidDataException("Invalid vector batch length.");
            if (batch.Count == 0) break;
            route.Batches++;
            neighbours.AddRange(batch);
        }
        return new(neighbours, cursor.DistanceEvaluations);
    }

    private static VectorSelection SelectNearest(SearchColumn column, Dictionary<string, SearchScalarRow> rows,
        float[] query, int nearest, bool allowApproximate, bool direct, CancellationToken token, IndexRoute? route)
    {
        var index = column.Vectors!;
        var precision = index.Precision;
        if (!Enum.IsDefined(precision) || (!allowApproximate && precision != VectorPrecision.Exact))
            throw new NotSupportedException("This vector index cannot guarantee exact selection.");
        var candidates = new EligibleVectors(rows, column.Slot);
        VectorSelection result;
        if (route is { Access: IndexPageAccess.Native })
            result = ReadVectorCursor(index, candidates, query, nearest, token, route);
        else
        {
            if (route is not null) route.Batches++;
            result = direct && index is IDirectVectorSelection fast
                ? fast.SelectDirect(candidates, query, nearest, token) : index.Select(candidates, query, nearest, token);
        }
        token.ThrowIfCancellationRequested();
        if (result?.Neighbours is not { } hits || hits.Count > nearest || result.DistanceEvaluations < 0 ||
            index.Precision != precision)
            throw new InvalidDataException("Invalid vector selection.");
        var metric = column.Space!.Model.Metric;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        double lastMerit = double.PositiveInfinity;
        string? previous = null;
        foreach (var (key, score) in hits)
        {
            var merit = metric == VectorMetric.CosineSimilarity ? score : -score;
            if (key is null || !candidates.TryGetVector(key, out _) || !seen.Add(key) || !double.IsFinite(score)
                || (metric == VectorMetric.CosineSimilarity ? Math.Abs(score) > 1 : score < 0)
                || merit > lastMerit || merit == lastMerit && string.CompareOrdinal(previous, key) >= 0)
                throw new InvalidDataException("A vector result was ineligible, duplicated or out of order.");
            lastMerit = merit;
            previous = key;
        }
        if (hits.Count < nearest && hits.Count < candidates.UpperBound)
            foreach (var candidate in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (!seen.Contains(candidate.Key)) throw new InvalidDataException("Incomplete vector selection.");
            }
        return result;
    }
}
