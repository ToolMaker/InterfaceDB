// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;

namespace InterfaceDB.Networking.Routing.Groups;

/// <summary>One match in one process. Session ownership and immutable state move together
/// under a single lock. Cross-machine orchestration can replace IGroupHandover.</summary>
internal sealed class LocalGroupHandover(TimeProvider clock) : IGroupHandover, ILocalGroupState
{
    private sealed record Slot(Guid Session, long LastWrite, ImmutableArray<byte> State);

    private readonly Lock _gate = new();
    private GroupPlan _current = GroupPlan.Empty;
    private Dictionary<string, Slot> _members = new(StringComparer.Ordinal);
    private long _latestWrite = -1;

    public GroupPlan Current { get { lock (_gate) return _current; } }

    public ValueTask<bool> TryCommitAsync(GroupPlan expected, GroupPlan proposed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(proposed);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!ReferenceEquals(_current, expected) || proposed.Tick <= _current.Tick || proposed.Tick <= _latestWrite)
                return ValueTask.FromResult(false);

            var next = new Dictionary<string, Slot>(StringComparer.Ordinal);
            var sessions = new HashSet<Guid>();
            foreach (var session in proposed.Sessions)
            {
                if (session.Id == Guid.Empty || !sessions.Add(session.Id) || session.Members.IsDefaultOrEmpty)
                    throw new ArgumentException("Session IDs must be unique and sessions nonempty.", nameof(proposed));
                foreach (var member in session.Members)
                {
                    var slot = _members.TryGetValue(member, out var previous)
                        ? previous with { Session = session.Id } : new Slot(session.Id, -1, default);
                    next.Add(member, slot);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            if (proposed.Sessions.Any(session => session.ValidUntil <= now)) return ValueTask.FromResult(false);
            _members = next;
            _current = proposed;
            return ValueTask.FromResult(true);
        }
    }

    public bool TryWrite(Guid session, string memberId, long tick, ReadOnlySpan<byte> state)
    {
        lock (_gate)
        {
            if (tick < _current.Tick || !_members.TryGetValue(memberId, out var slot) ||
                slot.Session != session || tick <= slot.LastWrite) return false;
            _members[memberId] = new(session, tick, ImmutableArray.Create(state));
            _latestWrite = Math.Max(tick, _latestWrite);
            return true;
        }
    }

    public bool TryRead(Guid session, string memberId, out ImmutableArray<byte> state)
    {
        lock (_gate)
        {
            state = default;
            if (!_members.TryGetValue(memberId, out var slot) || slot.Session != session) return false;
            state = slot.State;
            return !state.IsDefault;
        }
    }
}
