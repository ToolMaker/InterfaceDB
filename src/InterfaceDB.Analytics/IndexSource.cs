// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Analytics;

/// <summary>Provides a complete committed projection, with optional incremental changes.
/// A source binds one authorized data set. Never share a reader across different row scopes.</summary>
public interface IAnalyticsIndexSource<T> where T : class
{
    ValueTask<IAnalyticsReader> OpenAsync(IReadOnlyList<string> fields, IReadOnlyList<AnalyticsFilter> filters, bool trackChanges,
        CancellationToken cancellationToken);
}

/// <summary>Single consumer. Changes must remain pending until the corresponding view is accepted.
/// Start with a snapshot. Return another snapshot if changes were lost.</summary>
public interface IAnalyticsReader : IDisposable
{
    void Authorize();
    bool IsCurrent(long version);
    ValueTask<IAnalyticsView> CaptureAsync(CancellationToken cancellationToken);
}

/// <summary>RecordCount is the complete current source count, including on a delta.
/// Visit synchronously supplies stable IDs and a borrowed scalar array in requested field order.
/// The array is valid only until the callback returns. Only a confirmed deletion may
/// supply a null array. Null elements are data. TryAccept must reauthorize, verify and acknowledge
/// this view atomically with respect to committed changes. A count-only view may omit Visit.</summary>
public interface IAnalyticsView : IDisposable
{
    long Version { get; }
    bool IsSnapshot { get; }
    int RecordCount { get; }
    /// <summary>Number of rows to visit on a snapshot after optional index pruning.
    /// Filters are always checked again. Deltas must include every changed key.</summary>
    int CandidateCount => RecordCount;
    void Visit(Action<string, object?[]?> receive, CancellationToken cancellationToken);
    bool TryAccept();
}
