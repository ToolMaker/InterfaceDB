// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Reporting;

/// <summary>
/// Optional stream of committed records for an already authorized repository. Reads do not fill the
/// normal object cache. The owner must still guarantee completeness and snapshot consistency across
/// the scan. A decorator must retain its access checks when implementing this capability.
/// </summary>
public interface IReportSource<T> where T : class, IStoredContract<T>
{
    bool SupportsReportScan { get; }
    IAsyncEnumerable<T> ScanForReportAsync(CancellationToken cancellationToken = default);
}

internal static class ReportSource
{
    public static IAsyncEnumerable<T> Scan<T>(object source, CancellationToken token) where T : class, IStoredContract<T>
        => source is IReportSource<T> { SupportsReportScan: true } reporting
            ? reporting.ScanForReportAsync(token)
            : throw new NotSupportedException("This source does not offer scans without filling its object cache.");
}
