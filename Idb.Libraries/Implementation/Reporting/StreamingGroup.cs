// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Reporting;

/// <summary>One pass, bounded by the number of groups. No application record cache or page offsets.</summary>
public sealed class StreamingGroup : IGroup
{
    private sealed class Bucket(string? label)
    {
        private decimal _amount;
        private int _values;
        public int Records { get; private set; }

        public void Add(GroupOperation operation, decimal? input)
        {
            ++Records;
            if (input is not { } value || operation == GroupOperation.Count) return;
            _amount = operation switch
            {
                GroupOperation.Minimum => _values == 0 ? value : Math.Min(value, _amount),
                GroupOperation.Maximum => _values == 0 ? value : Math.Max(value, _amount),
                _ => _amount + value
            };
            ++_values;
        }

        public GroupRow Finish(GroupOperation operation) => new(label, Records, operation switch
        {
            GroupOperation.Count => Records,
            _ when _values == 0 => null,
            GroupOperation.Average => _amount / _values,
            _ => _amount
        });
    }

    public async ValueTask<GroupResult> CalculateAsync(GroupOperation operation, IAsyncEnumerable<GroupInput> rows,
        int maximumRows, int maximumGroups, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumGroups);
        if (!Enum.IsDefined(operation)) throw new ArgumentOutOfRangeException(nameof(operation));
        var buckets = new Dictionary<(string? Label, bool Missing), Bucket>();
        var total = new Bucket(null);
        token.ThrowIfCancellationRequested();
        await foreach (var row in rows.WithCancellation(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (total.Records >= maximumRows || row.Label is { Length: > 512 })
                throw new GroupLimitException();
            var key = (row.Label, row.Label is null);
            if (!buckets.TryGetValue(key, out var bucket))
            {
                if (buckets.Count >= maximumGroups) throw new GroupLimitException();
                buckets.Add(key, bucket = new(row.Label));
            }
            bucket.Add(operation, row.Value);
            total.Add(operation, row.Value);
        }
        token.ThrowIfCancellationRequested();
        return new(buckets.Values.Select(x => x.Finish(operation)).OrderBy(x => x.Label, StringComparer.Ordinal).ToArray(),
            total.Records, total.Finish(operation).Value);
    }
}
