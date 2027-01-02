// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Routing.Groups;

namespace InterfaceDB.Networking.P2P.Groups;

internal sealed class GroupCoordinator(IGroupPlanner planner, IGroupHandover handover, TimeProvider clock)
    : IGroupCoordinator, IDisposable
{
    private readonly SemaphoreSlim _serial = new(1, 1);
    private long _lastTick = -1;

    public GroupPlan Current => handover.Current;

    public async ValueTask<GroupUpdate> ReconcileAsync(GroupFrame frame, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentOutOfRangeException.ThrowIfNegative(frame.Tick);
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = handover.Current;
            if (frame.Tick <= current.Tick || frame.Tick < _lastTick) return GroupUpdate.Superseded;
            var proposed = planner.Plan(frame, current);
            _lastTick = frame.Tick;
            if (proposed is null || proposed.Sessions.Any(s => s.ValidUntil <= clock.GetUtcNow()))
                return GroupUpdate.Unmeasured;
            if (proposed.Tick != frame.Tick)
                throw new InvalidOperationException("The proposed handover must match the requested tick.");
            cancellationToken.ThrowIfCancellationRequested();
            return await handover.TryCommitAsync(current, proposed, cancellationToken).ConfigureAwait(false)
                ? GroupUpdate.Applied : GroupUpdate.Rejected;
        }
        finally { _serial.Release(); }
    }

    public void Dispose() => _serial.Dispose();
}
