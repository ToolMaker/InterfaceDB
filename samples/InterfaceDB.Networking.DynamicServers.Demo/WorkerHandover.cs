// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Routing.Groups;

namespace InterfaceDB.Development.Samples.Networking.DynamicServers;

/// <summary>The demo pauses writes at a tick boundary. Copy continuing players' last ticks
/// to new sessions and require confirmation before changing the single authority pointer.</summary>
internal sealed class WorkerHandover(IWorkers workers, TimeProvider clock) : IGroupHandover
{
    private GroupPlan _current = GroupPlan.Empty;
    public GroupPlan Current => Volatile.Read(ref _current);
    public int Transfers { get; private set; }

    public async ValueTask<bool> TryCommitAsync(GroupPlan expected, GroupPlan proposed, CancellationToken ct)
    {
        if (!ReferenceEquals(Current, expected) || proposed.Tick <= expected.Tick) return false;
        var existing = expected.Sessions.Select(g => g.Id).ToHashSet();
        var changed = proposed.Sessions.Where(g => !existing.Contains(g.Id)).ToArray();
        var moving = changed.SelectMany(g => g.Members).ToHashSet(StringComparer.Ordinal);
        var snapshots = new Dictionary<string, int>();
        foreach (var previous in expected.Sessions.Where(s => s.Members.Any(moving.Contains)))
        {
            var values = await workers.ReadAsync(previous.ServerLeaseId!.Value, previous.Id, ct);
            foreach (var id in previous.Members.Where(moving.Contains)) snapshots.Add(id, values[id]);
        }
        foreach (var group in changed)
        {
            var state = group.Members.ToDictionary(id => id, id => snapshots.GetValueOrDefault(id));
            await workers.WriteAsync(group.ServerLeaseId!.Value, group.Id, state, ct);
        }
        ct.ThrowIfCancellationRequested();
        if (proposed.Sessions.Any(s => s.ValidUntil <= clock.GetUtcNow()) ||
            !ReferenceEquals(Interlocked.CompareExchange(ref _current, proposed, expected), expected)) return false;
        Transfers += snapshots.Count;
        return true;
    }
}
