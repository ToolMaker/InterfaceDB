// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Relationships;

namespace InterfaceDB.Engine.Indexes;

internal readonly record struct PlacementMutation<T>(string Key, long Revision, T? Row) where T : class;

internal interface IPlacementPreparation<T> : IPlacementWorker where T : class
{
    ValueTask StageAsync(IReadOnlyList<PlacementMutation<T>> changes, CancellationToken token);
    void Decide(bool committed);
}

// Registered only for sources that opt in. A private target holds speculative changes
// under the source fence. Only the owner decides which state a validated read may accept.
internal sealed class PlacementCoordinator<T> where T : class, IStoredContract<T>
{
    private readonly PlacementPlan _plan;
    private readonly RelationshipPublication<T> _owner;
    private readonly PlacementDelivery[] _all;
    private readonly PlacementDelivery[][] _groups;
    private IPlacementPreparation<T>[][]? _targets;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private bool _ready;
    internal bool RequiresRows => _groups.Length != 0;

    internal PlacementCoordinator(PlacementPlan plan, PlacementKey source, RelationshipPublication<T> owner,
        IIndexTransactionStrategy? strategy)
    {
        _plan = plan;
        _owner = owner;
        _all = plan.Participants(source).Select(plan.Delivery).ToArray();
        foreach (var item in _all)
            if (item.Definition.Consistency == IndexConsistency.Eventual && item.Journal.Pending)
                item.RequestDelivery();
        var required = _all.Where(x => x.Definition.Consistency == IndexConsistency.Transactional)
            .ToDictionary(x => x.Definition.Name, StringComparer.Ordinal);
        if (required.Count == 0 || strategy is null)
        {
            _groups = required.Values.Select(x => new[] { x }).ToArray();
            return;
        }

        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = strategy.Plan(Array.AsReadOnly(required.Keys.ToArray())) ?? throw InvalidPlan();
        var groups = new List<PlacementDelivery[]>();
        foreach (var names in order)
        {
            if (names is not { Count: > 0 }) throw InvalidPlan();
            var group = new PlacementDelivery[names.Count];
            for (var i = 0; i < names.Count; i++)
            {
                if (names[i] is not { } name || !required.Remove(name, out var index)) throw InvalidPlan();
                positions.Add(name, groups.Count);
                group[i] = index;
            }
            groups.Add(group);
        }
        if (required.Count != 0) throw InvalidPlan();
        foreach (var group in groups)
            foreach (var participant in group)
                foreach (var name in participant.Definition.DependsOn)
                    if (positions.TryGetValue(name, out var prior) && prior >= positions[participant.Definition.Name])
                        throw new InvalidOperationException("Prepare prerequisite indexes before their dependents.");
        _groups = groups.ToArray();
        static InvalidOperationException InvalidPlan()
            => new("An index transaction strategy must include each transactional index exactly once.");
    }

    internal ValueTask<Decision> PrepareAsync(PlacementMutation<T> change, CancellationToken token)
        => PrepareAsync(RequiresRows ? [change] : null, token);

    internal async ValueTask<Decision> PrepareAsync(IReadOnlyList<PlacementMutation<T>>? changes,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (RequiresRows)
        {
            if (changes is not { Count: > 0 }) throw new InvalidOperationException("Missing index changes.");
            await _writer.WaitAsync(token).ConfigureAwait(false);
        }
        var decision = new Decision(this);
        try
        {
            if (RequiresRows && !_ready)
            {
                // Resolve services only after the source has finished construction.
                // The commit path can then use already bound participants even during shutdown.
                _targets ??= _groups.Select(group => group.Select(item =>
                    (IPlacementPreparation<T>)_plan.Resolve(item.Definition)).ToArray()).ToArray();
                foreach (var group in _targets)
                    foreach (var item in group)
                        await item.RefreshAsync(token).ConfigureAwait(false);
                _ready = true;
            }
            decision.Begin();
            if (_targets is not null)
                foreach (var group in _targets)
                {
                    if (group.Length == 1)
                        await group[0].StageAsync(changes!, token).ConfigureAwait(false);
                    else
                        await StageGroupAsync(group, changes!, token).ConfigureAwait(false);
                }
            token.ThrowIfCancellationRequested();
            return decision;
        }
        catch
        {
            decision.Dispose();
            throw;
        }
    }

    private static Task StageGroupAsync(IPlacementPreparation<T>[] group, IReadOnlyList<PlacementMutation<T>> changes,
        CancellationToken token)
    {
        // Capture synchronous errors as tasks so a failed sibling cannot release
        // the source fence while another destination is still preparing.
        async Task RunAsync(IPlacementPreparation<T> item) => await item.StageAsync(changes, token).ConfigureAwait(false);
        return Task.WhenAll(group.Select(RunAsync));
    }

    internal sealed class Decision(PlacementCoordinator<T> coordinator) : IDisposable
    {
        private int _admitted;
        private bool _fenced;
        private bool _committed;
        private bool _closed;
        private RelationshipPublication<T>.Change _fence;

        internal void Begin()
        {
            foreach (var item in coordinator._all)
            {
                item.Journal.Begin();
                _admitted++;
            }
            if (coordinator.RequiresRows)
            {
                _fence = coordinator._owner.Begin();
                _fenced = true;
            }
        }

        internal void Commit()
        {
            _committed = true;
            Dispose();
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            try
            {
                if (_fenced)
                {
                    if (!_committed) coordinator._ready = false;
                    foreach (var group in coordinator._targets!)
                        foreach (var item in group)
                            item.Decide(_committed);
                }
            }
            finally
            {
                // In doubt keep the reconciliation intent. Never replay a write to the owner.
                try
                {
                    for (int i = 0; i < _admitted; i++)
                        coordinator._all[i].Journal.End(needsRepair: true);
                }
                finally
                {
                    if (_fenced) _fence.Complete(advance: false);
                    if (coordinator.RequiresRows) coordinator._writer.Release();
                    for (int i = 0; i < _admitted; i++)
                        if (coordinator._all[i].Definition.Consistency == IndexConsistency.Eventual)
                            coordinator._all[i].RequestDelivery();
                }
            }
        }
    }
}
