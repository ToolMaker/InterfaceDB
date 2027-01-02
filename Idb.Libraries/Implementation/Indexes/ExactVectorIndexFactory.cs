// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Indexes;

/// <summary>Exact bounded top-k over the already indexed coordinates. No duplicate resident vector table.</summary>
public sealed class ExactVectorIndexFactory : IVectorIndexFactory
{
    internal static readonly ExactVectorIndexFactory Instance = new();
    public bool SupportsProtectedInput => true;
    public IVectorIndex Create(VectorIndexDefinition definition) => new ExactIndex(definition.Model.Metric);

    private sealed class ExactIndex(VectorMetric metric) : IVectorIndex
    {
        public VectorPrecision Precision => VectorPrecision.Exact;
        public void Upsert(string key, ReadOnlyMemory<float> vector) { }
        public void Remove(string key) { }
        public void Clear() { }
        public void Dispose() { }

        public VectorSelection Select(IVectorCandidates eligible, ReadOnlyMemory<float> query, int nearest,
            CancellationToken cancellationToken)
        {
            var top = new PriorityQueue<VectorNeighbour, (double Merit, string Key)>(
                Math.Min(nearest, eligible.UpperBound), WorstFirst.Instance);
            long distances = 0;
            foreach (var (key, vector) in eligible)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var score = VectorSpace.Measure(query.Span, vector.Span, metric);
                distances++;
                var merit = metric == VectorMetric.CosineSimilarity ? score : -score;
                if (top.Count < nearest) top.Enqueue(new(key, score), (merit, key));
                else top.EnqueueDequeue(new(key, score), (merit, key));
            }
            var ordered = new VectorNeighbour[top.Count];
            while (top.Count != 0) ordered[top.Count - 1] = top.Dequeue();
            return new(ordered, distances);
        }
    }

    private sealed class WorstFirst : IComparer<(double Merit, string Key)>
    {
        internal static readonly WorstFirst Instance = new();
        public int Compare((double Merit, string Key) x, (double Merit, string Key) y)
            => x.Merit == y.Merit ? string.CompareOrdinal(y.Key, x.Key) : x.Merit.CompareTo(y.Merit);
    }
}
