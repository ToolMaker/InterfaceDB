// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Maintenance;

/// <summary>Explicit application activity, not inferred subscriber liveness. May be shared across
/// schedulers; engine queue depth and retention safety are still checked independently.</summary>
public sealed class MaintenanceActivityHints : IMaintenanceActivitySource
{
    private int _activity, _window;
    public MaintenanceActivity Activity
    {
        get => (MaintenanceActivity)Volatile.Read(ref _activity);
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            Volatile.Write(ref _activity, (int)value);
        }
    }
    public bool MaintenanceWindowOpen
    { get => Volatile.Read(ref _window) != 0; set => Volatile.Write(ref _window, value ? 1 : 0); }
}
