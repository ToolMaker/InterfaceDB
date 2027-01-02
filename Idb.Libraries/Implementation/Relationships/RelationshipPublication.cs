// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;

namespace InterfaceDB.Repositories.Relationships;

// One per participating local store. This is internal commit publication, independent of
// optional public notifications. Never await I/O or invoke a getter under _gate.
internal sealed class RelationshipPublication<T> : IDisposable where T : class, IStoredContract<T>
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Supplemental> _supplemental = new(StringComparer.Ordinal);
    private IEnvelopeRepository<T>? _owner;
    private Action? _ensureReadable;
    private IIndexTransactionParticipant<T>? _participant;
    private long _indexStamp;
    private TaskCompletionSource? _settled;
    private int _active;
    private int _publishing;
    internal Func<string, long, bool>? CheckPublishedRevision { private get; set; }
    private bool _hasSupplemental;
    private long _generation;
    private bool _unavailable;
    private bool _disposed;

    internal PlacementCoordinator<T>? Coordinator { get; set; }

    internal PreparedIndexMutation Prepare(string key, T? row, object?[]? values, CancellationToken token)
        => Volatile.Read(ref _participant)?.Prepare(key, row, values, token) ?? default;

    internal SearchIndexServices? IndexFactory { get; set; }

    internal void Bind(IEnvelopeRepository<T> owner, Action ensureReadable)
    {
        if (_owner is not null) throw new InvalidOperationException("A relationship registration must have a single owner.");
        _owner = owner;
        _ensureReadable = ensureReadable;
    }

    internal bool Owns(IEnvelopeRepository<T> repository) => ReferenceEquals(_owner, repository);
    internal void EnsureReadable() => _ensureReadable!();

    internal IContractSubscription Attach(IIndexTransactionParticipant<T> participant)
    {
        if (Interlocked.CompareExchange(ref _participant, participant, null) is not null)
            throw new InvalidOperationException("A store can have only one index transaction participant.");
        return new Participation(this, participant);
    }

    // One registration owns both saves and deletes. Losing this channel disqualifies
    // the entire index, including any pending restart checkpoint.
    private sealed class Participation(RelationshipPublication<T> owner, IIndexTransactionParticipant<T> participant)
        : IContractSubscription
    {
        public bool IsDisposed => !ReferenceEquals(Volatile.Read(ref owner._participant), participant);
        public void Dispose() => Interlocked.CompareExchange(ref owner._participant, null, participant);
    }

    // Negative only during publication, never during the durable flush. A candidate
    // lookup validates its stamp twice without a lock or an allocation on a clean read.
    internal long IndexStamp => Volatile.Read(ref _indexStamp);

    internal ValueTask WaitForIndexesAsync(CancellationToken token)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_unavailable) throw new InvalidOperationException("Uncertain index publication. Reopen the store.");
            if (_publishing == 0) return ValueTask.CompletedTask;
            return new((_settled ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(token));
        }
    }

    internal long? Capture()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_unavailable)
                throw new InvalidOperationException("A write did not finish publication. Reopen before reading relationships.");
            return _active == 0 ? _generation : null;
        }
    }

    // A page may read the previous committed view during a durable flush.
    // Once any writer starts advancing revisions, withhold pages until its
    // entire batch has published. Other relationship snapshots remain stricter.
    internal long? CapturePage()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_unavailable) throw new InvalidOperationException("A write did not finish publication. Reopen before reading indexes.");
            return _active == 0 || (CheckPublishedRevision is not null && _publishing == 0) ? _generation : null;
        }
    }

    internal bool IsPageCurrent(long? stamp, IReadOnlyDictionary<string, T> rows)
    {
        if (stamp is null) return false;
        Func<string, long, bool>? check;
        lock (_gate)
        {
            if (_disposed || _unavailable || _generation != stamp || _publishing != 0) return false;
            if (_active == 0) return true;
            check = CheckPublishedRevision;
        }
        if (check is null) return false;
        foreach (var (key, item) in rows)
            if (item.Envelope is not { } envelope || !check(key, envelope.RevisionTimestampUtcMicroseconds)) return false;
        return CapturePage() == stamp;
    }

    // Retain only distinct IDs. Overflow or a lost refresh requires a fresh inventory.
    private List<Changes>? _followers;

    internal Changes Follow()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var changes = new Changes(this);
            (_followers ??= []).Add(changes);
            Volatile.Write(ref _hasSupplemental, true);
            return changes;
        }
    }

    internal sealed class Changes(RelationshipPublication<T> owner) : IDisposable
    {
        private HashSet<string>? _keys;
        internal void Record(string key)
        {
            if (_keys is null) return;
            _keys.Add(key);
            if (_keys.Count > 4096) _keys = null;
        }

        internal string[]? Pending(long stamp)
        {
            lock (owner._gate)
                return owner.Capture() == stamp ? _keys?.ToArray() : null;
        }

        // A coordinated writer still owns its fence. Only the one just-published
        // batch may separate the prepared destination from its last verified source.
        internal bool AcknowledgePrepared(long previous)
        {
            lock (owner._gate)
            {
                if (owner._unavailable || owner._disposed || owner._active != 1 ||
                    owner._publishing != 0 || owner._generation != previous + 1) return false;
                (_keys ??= new(StringComparer.Ordinal)).Clear();
                return true;
            }
        }

        internal bool Acknowledge(long stamp)
        {
            lock (owner._gate)
            {
                if (owner.Capture() != stamp) return false;
                (_keys ??= new(StringComparer.Ordinal)).Clear();
                return true;
            }
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                owner._followers?.Remove(this);
                Volatile.Write(ref owner._hasSupplemental, owner._supplemental.Count != 0 || owner._followers?.Count > 0);
            }
        }
    }

    // Memory and file owners can enter the publication interval in one step.
    // Durable embedded owners begin earlier so the last published view stays
    // readable throughout their flush.
    internal Change Begin(bool publishing = false)
    {
        lock (_gate)
        {
            _active++;
            if (publishing) StartPublishing();
        }
        return new(this, publishing);
    }

    // Admit the repair only if no writer started or published since verification.
    internal bool TryBeginRepair(long stamp, out Change change)
    {
        lock (_gate)
        {
            if (_active != 0 || _disposed || _unavailable || _generation != stamp)
            {
                change = default;
                return false;
            }
            _active++;
            StartPublishing();
            change = new(this, true);
            return true;
        }
    }

    private void StartPublishing()
    {
        if (++_publishing == 1) Volatile.Write(ref _indexStamp, -1);
    }

    // Keep a single local for the lifetime of the write. The default value represents
    // an unindexed endpoint. No per-commit object or second list of mutations is needed.
    internal struct Change(RelationshipPublication<T>? owner, bool publishing) : IDisposable
    {
        private bool _completed;
        private bool _storageMayHaveChanged = publishing;
        private bool _publishing = publishing;

        internal void Publishing()
        {
            if (owner is null || _publishing) return;
            lock (owner._gate)
            {
                owner.StartPublishing();
                _publishing = true;
            }
        }

        // A failed staging operation cannot have published a transaction.
        internal void Committing() => _storageMayHaveChanged = true;

        internal void Record(string key, T? entity, long order, object?[]? contractValues = null,
            in PreparedIndexMutation prepared = default)
        {
            if (owner is null) return;
            if (!_publishing) Publishing();
            try
            {
                var participant = Volatile.Read(ref owner._participant);
                if (prepared.IsPrepared || contractValues is null)
                    participant?.ApplyCommitted(key, entity, order, prepared);
                else
                    participant?.ApplyCommitted(key, entity, order, contractValues);
                InvalidateDerived(key);
            }
            catch (Exception error)
            {
                // Never change the outcome of a durable write if index publication fails.
                lock (owner._gate) owner._unavailable = true;
                Volatile.Read(ref owner._participant)?.Invalidate(error);
            }
        }

        internal void InvalidateDerived(string key)
        {
            if (owner is null || !Volatile.Read(ref owner._hasSupplemental)) return;
            lock (owner._gate)
            {
                foreach (var slot in owner._supplemental.Values) slot.Invalidate(key);
                if (owner._followers is { } followers)
                    foreach (var changes in followers) changes.Record(key);
            }
        }

        internal void Complete(bool advance = true)
        {
            if (_completed || owner is null) return;
            _completed = true;
            lock (owner._gate)
            {
                if (advance) owner._generation++;
                owner._active--;
                if (_publishing && --owner._publishing == 0)
                {
                    Volatile.Write(ref owner._indexStamp, owner._generation);
                    owner._settled?.TrySetResult();
                    owner._settled = null;
                }
            }
        }

        public void Dispose()
        {
            if (_completed || owner is null) return;
            try
            {
                if (!_storageMayHaveChanged) return;
                lock (owner._gate) owner._unavailable = true;
                Volatile.Read(ref owner._participant)?.Invalidate(
                    new InvalidOperationException("A store commit did not finish index publication."));
            }
            finally { Complete(advance: _storageMayHaveChanged); }
        }
    }

    // Missing properties stay out of the ordinary query planner and persistent catalog.
    // Only re-read keys touched since the last linked read. The shared slot never holds entities.
    internal async ValueTask<Supplemental?> GetSupplementalAsync(
        RelationshipPath path, IEnvelopeRepository<T> envelopes, long stamp, RelationshipOptions limits,
        CancellationToken cancellationToken)
    {
        Supplemental? existing;
        string[]? dirty;
        lock (_gate)
        {
            if (Capture() != stamp) return null;
            _supplemental.TryGetValue(path.Name, out existing);
            if (existing is { Dirty.Count: 0 }) return existing.Rent(limits);
            dirty = existing?.Dirty?.ToArray();
        }

        if (dirty is null)
        {
            var fresh = (IndexFactory ?? SearchIndexServices.Default).Create<T>(null, [path.AsIndex()]);
            try
            {
                var budget = new RelationshipBudget(limits);
                await foreach (var envelope in envelopes.EnumerateAsync(cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (budget.Count >= limits.MaximumObjects)
                        throw new RelationshipLimitException(nameof(limits.MaximumObjects));
                    var values = fresh.ExtractValues(RelationshipRecords.Read(envelope));
                    budget.Add(envelope.EnvelopeCacheKey, values[0]);
                    fresh.UpsertValues(envelope.EnvelopeCacheKey, values);
                }

                lock (_gate)
                {
                    if (Capture() != stamp) return null;
                    if (_supplemental.TryGetValue(path.Name, out var current) && current != existing)
                        return current.Rent(limits);
                    var installed = new Supplemental(fresh, budget);
                    _supplemental[path.Name] = installed;
                    Volatile.Write(ref _hasSupplemental, true);
                    fresh = null;
                    existing?.Release();
                    return installed.Rent(limits);
                }
            }
            finally { fresh?.Dispose(); }
        }

        var changes = new Dictionary<string, object?[]>(StringComparer.Ordinal);
        var repairBudget = new RelationshipBudget(limits);
        await foreach (var window in EnvelopeBatchEnumeration.ReadIndexedWindowsAsync(envelopes, dirty, cancellationToken)
            .ConfigureAwait(false))
        {
            for (var i = 0; i < window.Rows.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (repairBudget.Count >= limits.MaximumObjects)
                    throw new RelationshipLimitException(nameof(limits.MaximumObjects));
                var envelope = window.Rows[i] ?? throw new InvalidDataException("A relationship read returned an invalid envelope.");
                object?[] values = [path.Read(RelationshipRecords.Read(envelope))];
                repairBudget.Add(envelope.EnvelopeCacheKey, values[0]);
                changes.Add(envelope.EnvelopeCacheKey, values);
            }
            if (!window.Incomplete) continue;
            // An omitted row can be an incomplete or restricted read. Keep the slot
            // dirty unless the owner confirms that the physical key is gone.
            foreach (var key in window.MissingKeys())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (envelopes is IPhysicalEnvelopeLookup lookup &&
                    !await lookup.ExistsPhysicalAsync(key, cancellationToken).ConfigureAwait(false)) continue;
                if (Capture() != stamp) return null;
                throw new InvalidDataException("A missing relationship record could not be verified against committed storage.");
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (Capture() != stamp) return null;
            if (existing!.Dirty!.Count != 0)
            {
                // Check the entire resulting slot, including keys retained from the previous build.
                // A rejected repair must never leave a half-updated slot marked usable.
                var budget = existing.Budget.WithLimits(limits);
                foreach (var key in dirty)
                    if (existing.Index.GetValues(key) is { } old) budget.Remove(key, old[0]);
                foreach (var change in changes) budget.Add(change.Key, change.Value[0]);
                budget.Validate(limits);
                foreach (var key in dirty)
                {
                    if (changes.TryGetValue(key, out var values)) existing.Index.UpsertValues(key, values);
                    else existing.Index.Remove(key);
                }
                existing.Budget = budget;
                existing.Dirty.Clear();
            }
            return existing.Rent(limits);
        }
    }

    // One registration reference plus a short-lived reference per query. A writer can
    // force a rebuild while a previous query is still using the retired posting lists.
    internal sealed class Supplemental(ITypedSearchIndex<T> index, RelationshipBudget budget)
    {
        private int _references = 1;
        internal RelationshipBudget Budget { get; set; } = budget;

        internal Supplemental Rent(RelationshipOptions limits)
        {
            Budget.Validate(limits);
            Interlocked.Increment(ref _references);
            return this;
        }

        internal void Release()
        {
            if (Interlocked.Decrement(ref _references) == 0) Index.Dispose();
        }

        internal ITypedSearchIndex<T> Index => index;
        internal HashSet<string>? Dirty { get; private set; } = new(StringComparer.Ordinal);

        internal void Invalidate(string key)
        {
            Dirty?.Add(key);
            if (Dirty?.Count > 4096) Dirty = null; // Rebuild after a large batch instead of retaining every key.
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _settled?.TrySetResult();
            _settled = null;
            foreach (var slot in _supplemental.Values) slot.Release();
            _supplemental.Clear();
        }
    }
}
