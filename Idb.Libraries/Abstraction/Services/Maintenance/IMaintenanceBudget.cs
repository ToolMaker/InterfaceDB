// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Maintenance;

/// <summary>Share one instance across participating stores on a device. Not an OS-wide limiter.
/// Acquire outside store locks, keep work units bounded, and account for both copied reads and writes.</summary>
public interface IMaintenanceBudget
{
    long MaximumWorkUnitBytes { get; }
    ValueTask<IDisposable> AcquireAsync(long ioBytes, CancellationToken cancellationToken = default);
    MaintenanceBudgetStatistics Statistics { get; }
}

public readonly record struct MaintenanceBudgetStatistics(
    int ActiveUnits, int WaitingUnits, long AdmittedUnits, long AdmittedIoBytes, TimeSpan AdmissionWait);
