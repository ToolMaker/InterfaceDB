// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Analytics;

internal sealed class LocalAnalyticsExecutor<T>(IAnalyticsIndexSource<T> source) : IAnalyticsExecutor<T>
    where T : class
{
    public IAnalyticsReport Open(AnalyticsQuery<T> query, AnalyticsLimits limits, bool maintain)
        => new Report(source, query, limits, maintain);

    private sealed class Report(IAnalyticsIndexSource<T> source, AnalyticsQuery<T> query,
        AnalyticsLimits limits, bool maintain) : IAnalyticsReport
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Projection<T> _projection = new(query);
        private IAnalyticsReader? _reader;
        private LocalAggregate? _state;
        private AnalyticsResult? _cached;
        private bool _disposed;

        public async ValueTask<AnalyticsResult> ReadAsync(CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                // A denied caller cannot read, invalidate or rebuild a shared report.
                // Recheck before touching the cached result, outside the mutation guard.
                _reader?.Authorize();
                for (int attempt = 1; ; attempt++)
                {
                    bool incremental = false;
                    try
                    {
                        if (_reader is null)
                        {
                            _reader = await source.OpenAsync(_projection.Fields, query.Filters, maintain, cancellationToken)
                                .ConfigureAwait(false);
                            _reader.Authorize();
                        }
                        if (_cached is { } cached && _reader.IsCurrent(cached.Version)) return cached;

                        using var view = await _reader.CaptureAsync(cancellationToken).ConfigureAwait(false);
                        incremental = !view.IsSnapshot && _state is not null;
                        var result = Calculate(view, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!view.TryAccept()) throw new AnalyticsConcurrencyException();
                        if (maintain) _cached = result with { RowsExamined = 0, Rebuilt = false };
                        return result;
                    }
                    catch (Exception error)
                    {
                        // A failed visit may have applied part of a delta. Never serve those
                        // totals. Reopen from a snapshot on the next attempt. For a transient
                        // over-limit group swap, the final snapshot may still be within budget.
                        Reset();
                        if (attempt >= 3 || !(error is AnalyticsConcurrencyException ||
                            incremental && error is AnalyticsLimitException or OverflowException)) throw;
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
            }
            finally { _gate.Release(); }
        }

        private AnalyticsResult Calculate(IAnalyticsView view, CancellationToken token)
        {
            if (view.RecordCount < 0) throw new InvalidDataException("Negative analytics source count.");
            if (_projection.Fields.Count == 0)
                return new(new(view.RecordCount, 0, null, null, null, null), [], view.Version,
                    DateTimeOffset.UtcNow, 0, false);

            if (view.IsSnapshot)
                _state = new(maintain, _projection.HasMeasure, limits.MaximumGroups);
            var state = _state ?? throw new InvalidDataException("The first analytics view must be a snapshot.");
            int expected = view.IsSnapshot ? view.CandidateCount : -1;
            if (view.IsSnapshot && (expected < 0 || expected > view.RecordCount))
                throw new InvalidDataException("Invalid indexed candidate count.");
            if (expected > limits.MaximumRows) throw TooManyRows();

            int examined = 0;
            object?[] tuple = query.Dimensions.IsEmpty ? [] : new object?[query.Dimensions.Length];
            view.Visit((key, row) =>
            {
                token.ThrowIfCancellationRequested();
                if (++examined > limits.MaximumRows) throw TooManyRows();
                if (view.IsSnapshot && row is null)
                    throw new InvalidDataException("A snapshot omitted a committed record.");
                _projection.Apply(state, key, row, tuple);
            }, token);
            if (view.IsSnapshot && examined != expected)
                throw new InvalidDataException("The analytics source returned an incomplete snapshot.");

            var result = state.Result(view.Version, DateTimeOffset.UtcNow, examined, view.IsSnapshot, token);
            if (result.Total.Count > limits.MaximumRows) throw TooManyRows();
            if (result.Total.Count > view.RecordCount ||
                query.Filters.IsEmpty && result.Total.Count != view.RecordCount)
                throw new InvalidDataException("The report disagrees with the source record count.");
            return result;
        }

        private static AnalyticsLimitException TooManyRows()
            => new("The report exceeds MaximumRows. Narrow the indexed filter or raise the limit.");

        private void Reset()
        {
            _state = null;
            _cached = null;
            var reader = _reader;
            _reader = null;
            reader?.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                _disposed = true;
                Reset();
            }
            finally { _gate.Release(); }
        }
    }
}
