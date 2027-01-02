// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Maintenance;

/// <summary>Explicitly constructed optional maintenance scheduling. No timer or background loop is
/// started by these options or the scheduler. Providers/applications own polling and shutdown.</summary>
public sealed record CompactionScheduleOptions
{
    public ICompactionPolicy Policy { get; init; } = new CompactionPolicy();
    public IMaintenanceActivitySource? ActivitySource { get; init; }
    public TimeSpan MinimumProbeInterval { get; init; } = TimeSpan.FromSeconds(15);
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public MaintenanceNotificationOptions Notifications { get; init; } = new();

    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Policy);
        ArgumentNullException.ThrowIfNull(TimeProvider);
        ArgumentNullException.ThrowIfNull(Notifications);
        Notifications.Validate();
        if (MinimumProbeInterval < TimeSpan.Zero || MinimumProbeInterval > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(MinimumProbeInterval));
    }
}
