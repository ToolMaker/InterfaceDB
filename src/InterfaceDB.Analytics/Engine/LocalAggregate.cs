// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Analytics;

// Single-reader state. A maintained report retains only the previous contribution
// of each matching record. A one-off calculation retains just the totals per group.
internal sealed class LocalAggregate(bool tracked, bool hasMeasure, int maximumGroups)
{
    private readonly Bucket _total = new([], tracked && hasMeasure);
    private readonly Dictionary<string, Contribution>? _previous = tracked ? new(StringComparer.Ordinal) : null;
    private Dictionary<object?[], Bucket>? _groups;

    private readonly record struct Contribution(Bucket? Group, decimal? Amount);

    // The input reuses its tuple for the next row. Keep one stable key per group.
    // Null tuple means deleted or excluded. An empty tuple requests totals only.
    internal void Apply(string id, object?[]? dimensions, decimal? amount)
    {
        if (dimensions is null)
        {
            if (_previous is not null && _previous.Remove(id, out var removed))
            {
                RemoveGroup(removed);
                _total.Remove(removed.Amount);
            }
            return;
        }

        if (!hasMeasure) amount = null;
        var group = dimensions.Length == 0 ? null : _groups?.GetValueOrDefault(dimensions);
        if (_previous is not null && _previous.TryGetValue(id, out var prior))
        {
            if (group == prior.Group && (group is not null || dimensions.Length == 0))
            {
                if (prior.Amount == amount) return;
                group?.Remove(prior.Amount);
            }
            else RemoveGroup(prior);

            if (prior.Amount != amount)
            {
                _total.Remove(prior.Amount);
                _total.Add(amount);
            }
        }
        else _total.Add(amount);

        if (dimensions.Length != 0)
        {
            if (group is null)
            {
                _groups ??= new(DimensionComparer.Instance);
                if (_groups.Count >= maximumGroups)
                    throw new AnalyticsLimitException("The report exceeds its group limit.");
                var key = (object?[])dimensions.Clone();
                group = new(key, _previous is not null && hasMeasure);
                _groups.Add(key, group);
            }
            group.Add(amount);
        }
        if (_previous is not null) _previous[id] = new(group, amount);
    }

    private void RemoveGroup(Contribution prior)
    {
        if (prior.Group is not { } group) return;
        group.Remove(prior.Amount);
        if (group.Count == 0) _groups!.Remove(group.Dimensions);
    }

    internal AnalyticsResult Result(long version, DateTimeOffset verifiedAt, int rowsExamined, bool rebuilt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IReadOnlyList<AnalyticsGroup> groups = Array.Empty<AnalyticsGroup>();
        if (_groups is { Count: > 0 })
        {
            var rows = new AnalyticsGroup[_groups.Count];
            int i = 0;
            foreach (var group in _groups.Values)
            {
                token.ThrowIfCancellationRequested();
                rows[i++] = group.Snapshot();
            }
            groups = Array.AsReadOnly(rows);
        }
        return new(_total.Totals(), groups, version, verifiedAt, rowsExamined, rebuilt);
    }

    private sealed class DimensionComparer : IEqualityComparer<object?[]>
    {
        internal static readonly DimensionComparer Instance = new();

        public bool Equals(object?[]? x, object?[]? y) =>
            ReferenceEquals(x, y) || x is not null && y is not null && x.AsSpan().SequenceEqual(y);

        public int GetHashCode(object?[] values)
        {
            if (values.Length == 1) return values[0]?.GetHashCode() ?? 0;
            var hash = new HashCode();
            foreach (var value in values) hash.Add(value);
            return hash.ToHashCode();
        }
    }

    private sealed class Bucket(object?[] dimensions, bool tracked)
    {
        internal object?[] Dimensions { get; } = dimensions;
        internal long Count { get; private set; }
        private long _valueCount;
        private decimal _sum, _min, _max;
        private AnalyticsGroup? _snapshot;

        // Only maintained reports need to find a replacement extreme on removal.
        // A single distinct amount needs neither collection, even with many rows.
        private SortedSet<decimal>? _ordered;
        private Dictionary<decimal, long>? _extraCopies;

        // Decimal can round fractional digits to fit the significand even in a
        // checked addition. A lost contribution would survive a later deletion.
        // Only verify reversibility when the operation actually reduced scale.
        private void AdjustSum(decimal change)
        {
            var next = checked(_sum + change);
            if ((next.Scale < _sum.Scale && next - change != _sum) ||
                (next.Scale < change.Scale && next - _sum != change))
                throw new OverflowException("The report sum would lose decimal precision.");
            _sum = next;
        }

        internal void Add(decimal? value)
        {
            _snapshot = null;
            Count++;
            if (value is not { } amount) return;
            AdjustSum(amount);
            if (_valueCount == 0) _min = _max = amount;
            else
            {
                if (tracked && (_ordered is not null || amount != _min))
                {
                    if (_ordered is null)
                    {
                        _ordered = [_min];
                        if (_valueCount > 1) _extraCopies = new() { [_min] = _valueCount - 1 };
                    }
                    if (!_ordered.Add(amount))
                    {
                        _extraCopies ??= new();
                        _extraCopies[amount] = _extraCopies.GetValueOrDefault(amount) + 1;
                    }
                }
                if (amount < _min) _min = amount;
                if (amount > _max) _max = amount;
            }
            _valueCount++;
        }

        internal void Remove(decimal? value)
        {
            _snapshot = null;
            Count--;
            if (value is not { } amount) return;
            AdjustSum(-amount);
            _valueCount--;
            if (_ordered is null) return;
            if (_extraCopies is not null && _extraCopies.TryGetValue(amount, out var extra))
            {
                if (extra == 1) _extraCopies.Remove(amount);
                else _extraCopies[amount] = extra - 1;
                return;
            }
            _ordered.Remove(amount);
            if (amount == _min) _min = _ordered.Min;
            if (amount == _max) _max = _ordered.Max;
            if (_ordered.Count == 1)
            {
                _ordered = null;
                _extraCopies = null;
            }
        }

        internal AnalyticsGroup Snapshot() => _snapshot ??= new(Array.AsReadOnly(Dimensions), Totals());

        internal AnalyticsTotals Totals() => _valueCount == 0
            ? new(Count, 0, null, null, null, null)
            : new(Count, _valueCount, _sum, _sum / _valueCount, _min, _max);
    }
}
