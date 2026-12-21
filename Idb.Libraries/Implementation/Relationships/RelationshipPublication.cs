using Idb.Core.Abstractions.Indexes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Exceptions;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Indexes;
using Idb.Libraries.Implementation.Serialization;

namespace Idb.Libraries.Implementation.Relationships;

// One per opted-in local store. This is internal commit publication, independent of
// optional public notifications. Never await I/O or invoke a getter under _gate.
internal sealed class RelationshipPublication<T> : IDisposable where T : class, IStoredContract<T>
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Supplemental> _supplemental = new(StringComparer.Ordinal);
    private IEnvelopeRepository<T>? _owner;
    private Action? _ensureReadable;
    private Action<string, T?, long>? _publish;
    private int _active;
    private bool _hasSupplemental;
    private long _generation;
    private bool _unavailable;
    private bool _disposed;

    internal IPropertyIndexFactory? IndexFactory { private get; set; }

    internal void Bind(IEnvelopeRepository<T> owner, Action ensureReadable)
    {
        if (_owner is not null) throw new InvalidOperationException("A relationship registration must have a single owner.");
        _owner = owner;
        _ensureReadable = ensureReadable;
    }

    internal bool Owns(IEnvelopeRepository<T> repository) => ReferenceEquals(_owner, repository);
    internal void EnsureReadable() => _ensureReadable!();

    internal void Attach(Action<string, T?, long> publish)
        => Volatile.Write(ref _publish, publish);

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

    internal Change Begin()
    {
        lock (_gate) _active++;
        return new(this);
    }

    internal sealed class Change(RelationshipPublication<T> owner) : IDisposable
    {
        private bool _completed;
        private bool _storageMayHaveChanged;

        // A failed staging operation cannot have published a transaction.
        internal void Committing() => _storageMayHaveChanged = true;

        internal void Record(string key, T? entity, long order)
        {
            try
            {
                Volatile.Read(ref owner._publish)?.Invoke(key, entity, order);
                // No slot can be installed while this writer is active. Existing
                // exact indexes need no second pass or per-record publication lock.
                if (Volatile.Read(ref owner._hasSupplemental))
                    lock (owner._gate)
                        foreach (var slot in owner._supplemental.Values) slot.Invalidate(key);
            }
            catch
            {
                // Never change the outcome of a durable write if index publication fails.
                lock (owner._gate) owner._unavailable = true;
            }
        }

        internal void Complete()
        {
            if (_completed) return;
            _completed = true;
            lock (owner._gate)
            {
                owner._generation++;
                owner._active--;
            }
        }

        public void Dispose()
        {
            if (_completed) return;
            if (_storageMayHaveChanged)
                lock (owner._gate) owner._unavailable = true;
            Complete();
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
            var fresh = new SearchIndexStore<T>(null, [path.AsIndex()], IndexFactory);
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
        await foreach (var envelope in EnvelopeBatchEnumeration.ReadAsync(envelopes, dirty, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (repairBudget.Count >= limits.MaximumObjects)
                throw new RelationshipLimitException(nameof(limits.MaximumObjects));
            object?[] values = [path.Read(RelationshipRecords.Read(envelope))];
            repairBudget.Add(envelope.EnvelopeCacheKey, values[0]);
            changes.Add(envelope.EnvelopeCacheKey, values);
        }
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
    internal sealed class Supplemental(SearchIndexStore<T> index, RelationshipBudget budget)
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

        internal SearchIndexStore<T> Index => index;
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
            foreach (var slot in _supplemental.Values) slot.Release();
            _supplemental.Clear();
        }
    }
}
