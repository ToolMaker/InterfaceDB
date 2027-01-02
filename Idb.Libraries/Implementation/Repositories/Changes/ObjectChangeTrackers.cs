// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.ComponentModel;
using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories;

// A deferred strategy needs no baseline, has no application callbacks and
// can be initialized immediately before the first setter or state request.
internal interface ITrackerDeferral<in T>
{
    bool CanDefer(T entity);
}

/// <summary>Built-in edit strategies. Custom factories can be registered per repository.</summary>
public enum ChangeTrackingMode { Boolean, Snapshot, Property }

public sealed class ObjectChangeTrackerFactory<T>(ChangeTrackingMode mode = ChangeTrackingMode.Boolean)
    : IObjectChangeTrackerFactory<T>, ITrackerDeferral<T> where T : class, IStoredContract<T>
{
    internal static readonly ObjectChangeTrackerFactory<T> Default = new();

    bool ITrackerDeferral<T>.CanDefer(T entity) =>
        mode is ChangeTrackingMode.Boolean or ChangeTrackingMode.Property &&
        entity is not IChangeTracking &&
        ChangeMembers<T>.For(entity) is { Complete: true, Unobserved.Length: 0 };

    public IObjectChangeTracker<T> Create(IObjectChangeContext<T> context) => mode switch
    {
        ChangeTrackingMode.Boolean => new BooleanChangeTracker<T>(context),
        ChangeTrackingMode.Snapshot => new SnapshotChangeTracker<T>(context),
        ChangeTrackingMode.Property => new PropertyChangeTracker<T>(context),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}

/// <summary>One flag for generated scalar setters. Reject reloads the committed record.</summary>
public sealed class BooleanChangeTracker<T> : IObjectChangeTracker<T> where T : class, IStoredContract<T>
{
    private readonly IObjectChangeContext<T> _context;
    private readonly ChangeBaseline<T>? _unobserved;
    private readonly IChangeTracking? _native;
    private readonly bool _unknown;
    private bool _changed;

    public BooleanChangeTracker(IObjectChangeContext<T> context)
    {
        _context = context;
        _native = context.Entity as IChangeTracking;
        if (_native is not null) return;
        var layout = ChangeMembers<T>.For(context.Entity);
        // Unknown getters must never be opened just to check for pending edits.
        // No safe negative answer means use the repository's normal comparison.
        _unknown = !layout.Complete;
        if (layout.Unobserved.Length != 0)
            _unobserved = new(context.Entity, layout.Unobserved);
    }

    public bool IsChanged => _changed || _unknown || _native?.IsChanged == true || _unobserved?.IsChanged == true;
    public void MarkChanged() => _changed = true;
    public void AcceptChanges()
    {
        _native?.AcceptChanges();
        _unobserved?.Capture();
        _changed = false;
    }

    public ValueTask<T> RejectChangesAsync(CancellationToken cancellationToken = default)
        => _context.ReloadAsync(cancellationToken);
}

/// <summary>Retains original values for local comparison and restoration, including mutable collections.</summary>
public sealed class SnapshotChangeTracker<T> : IObjectChangeTracker<T> where T : class, IStoredContract<T>
{
    private readonly IObjectChangeContext<T> _context;
    private readonly ChangeBaseline<T>? _baseline;

    public SnapshotChangeTracker(IObjectChangeContext<T> context)
    {
        _context = context;
        var layout = ChangeMembers<T>.For(context.Entity);
        if (layout.Complete) _baseline = new(context.Entity, layout.All);
    }

    public bool IsChanged => _baseline?.IsChanged ?? true;
    public void MarkChanged() { } // Current values, including reversions, determine the outcome.
    public void AcceptChanges() => _baseline?.Capture();

    public ValueTask<T> RejectChangesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_baseline is null) return _context.ReloadAsync(cancellationToken);
        _baseline.Restore();
        return ValueTask.FromResult(_context.Entity);
    }
}

/// <summary>Remember each observable scalar only on its first edit. Restore just the edited properties.</summary>
public sealed class PropertyChangeTracker<T> : IObjectChangeTracker<T> where T : class, IStoredContract<T>
{
    private readonly IObjectChangeContext<T> _context;
    private readonly ChangeMembers<T> _layout;
    private readonly ChangeBaseline<T>? _unobserved;
    private Dictionary<ChangeMember<T>, object?>? _originals;
    private bool _unknown;

    public PropertyChangeTracker(IObjectChangeContext<T> context)
    {
        _context = context;
        _layout = ChangeMembers<T>.For(context.Entity);
        if (_layout.Unobserved.Length != 0) _unobserved = new(context.Entity, _layout.Unobserved);
    }

    public bool IsChanged
    {
        get
        {
            if (_unknown || !_layout.Complete || _unobserved?.IsChanged == true) return true;
            if (_originals is not null)
                foreach (var (member, original) in _originals)
                    if (member.Differs(_context.Entity, original)) return true;
            return false;
        }
    }

    public void MarkChanged() => _unknown = true;
    public void PropertyChanging(string propertyName)
    {
        if (!_layout.Complete) return;
        foreach (var member in _layout.All)
        {
            if (member.Name != propertyName) continue;
            if (member.Observed && !(_originals ??= []).ContainsKey(member))
                _originals.Add(member, member.Capture(_context.Entity));
            return;
        }
        _unknown = true;
    }

    public void AcceptChanges()
    {
        _originals?.Clear();
        _unknown = false;
        _unobserved?.Capture();
    }

    public ValueTask<T> RejectChangesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_unknown || !_layout.Complete) return _context.ReloadAsync(cancellationToken);
        if (_originals is not null)
        {
            foreach (var (member, original) in _originals)
                if (member.Differs(_context.Entity, original)) member.Restore(_context.Entity, original);
            _originals.Clear();
        }
        _unobserved?.Restore();
        return ValueTask.FromResult(_context.Entity);
    }
}

internal sealed class ChangeBaseline<T>(T entity, ChangeMember<T>[] members)
{
    private readonly object?[] _values = new object?[members.Length];

    internal void Capture()
    {
        for (int i = 0; i < members.Length; i++) _values[i] = members[i].Capture(entity);
    }

    internal bool IsChanged
    {
        get
        {
            for (int i = 0; i < members.Length; i++)
                if (members[i].Differs(entity, _values[i])) return true;
            return false;
        }
    }

    internal void Restore()
    {
        for (int i = 0; i < members.Length; i++)
            if (members[i].Differs(entity, _values[i])) members[i].Restore(entity, _values[i]);
    }
}
