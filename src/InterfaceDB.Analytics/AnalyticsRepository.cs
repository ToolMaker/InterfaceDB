// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Analytics;

internal sealed class AnalyticsRepository<T> : IAnalyticsRepository<T>, IAsyncDisposable where T : class
{
    private readonly IAnalyticsExecutor<T> _executor;
    private readonly AnalyticsLimits _limits;
    private readonly Dictionary<string, Lazy<IAnalyticsReport>> _reports;
    private readonly Lazy<IAnalyticsReport> _count;
    private readonly object _gate = new();
    private bool _disposed;

    internal AnalyticsRepository(IAnalyticsExecutor<T> executor,
        Dictionary<string, Lazy<IAnalyticsReport>> named,
        AnalyticsLimits limits)
    {
        _executor = executor;
        _limits = limits;
        _reports = named;
        _count = new(() => executor.Open(new(), limits, true));
    }

    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        foreach (var name in _reports.Keys)
            await ReadAsync(name, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<long> CountAsync(CancellationToken cancellationToken = default)
        => (await GetReport(_count, cancellationToken).ReadAsync(cancellationToken).ConfigureAwait(false)).Total.Count;

    public ValueTask<AnalyticsResult> ReadAsync(string reportName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportName);
        if (!_reports.TryGetValue(reportName, out var report)) throw new KeyNotFoundException("Unknown report name.");
        return GetReport(report, cancellationToken).ReadAsync(cancellationToken);
    }

    private IAnalyticsReport GetReport(Lazy<IAnalyticsReport> report, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        if (report.IsValueCreated) return report.Value;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return report.Value;
        }
    }

    public async ValueTask<AnalyticsResult> QueryAsync(AnalyticsQuery<T> query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        AnalyticsModel<T>.Validate(query);
        await using var report = _executor.Open(query, _limits, false);
        return await report.ReadAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Volatile.Write(ref _disposed, true);
        }
        List<Exception>? errors = null;
        foreach (var item in _reports.Values.Append(_count))
        {
            if (!item.IsValueCreated) continue;
            try { await item.Value.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        if (errors is not null) throw new AggregateException(errors);
    }
}
