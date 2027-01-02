// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics.CodeAnalysis;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;

namespace InterfaceDB.Repositories;

/// <summary>
/// Bounded, in-process staging for independent saves. The repository is borrowed and must
/// outlive the queue. Keep one queue per owner, database and authenticated scope.
/// </summary>
public sealed class RepositoryWriteQueue<T> : IRepositoryWriteQueue<T> where T : class, IStoredContract<T>
{
    private readonly IRepository<T> _repository;
    private readonly IWriteSnapshotter<T> _snapshotter;
    private readonly RepositoryWriteQueueOptions _options;
    private readonly SemaphoreSlim _parallelism;
    private readonly Lock _gate = new();
    private readonly HashSet<Submission> _pending = [];
    private readonly Dictionary<string, Submission> _tails = new(StringComparer.Ordinal);
    private bool _accepting = true;
    private long _bytes, _succeeded, _failed, _unchanged;

    private sealed class Submission
    {
        internal readonly TaskCompletionSource<T> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Settled = Task.CompletedTask;
    }

    public RepositoryWriteQueue(IRepository<T> repository, IWriteSnapshotter<T> snapshotter, RepositoryWriteQueueOptions options)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(snapshotter);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaximumPending);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaximumPendingBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaximumConcurrentSaves);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.MaximumConcurrentSaves, options.MaximumPending);
        _repository = repository;
        _snapshotter = snapshotter;
        _options = options;
        _parallelism = new(options.MaximumConcurrentSaves, options.MaximumConcurrentSaves);
    }

    public RepositoryWriteQueueStatus Status
    {
        get { lock (_gate) return new(_pending.Count, _bytes, _succeeded, _failed, _accepting) { Unchanged = _unchanged }; }
    }

    public bool TrySubmit(T entity, [NotNullWhen(true)] out Task<T>? completion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        cancellationToken.ThrowIfCancellationRequested();
        completion = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(!_accepting, this);
            if (_pending.Count == _options.MaximumPending) return false;
        }

        // No application code under the queue lock. A competing submit can take the
        // last slot during capture, in which case the snapshot is simply discarded.
        var snapshot = _snapshotter.Capture(entity);
        if (snapshot.Entity is null || ReferenceEquals(entity, snapshot.Entity) || snapshot.Bytes <= 0)
            throw new InvalidOperationException("A write requires a private, positively charged snapshot.");
        var original = entity.Envelope;
        var captured = snapshot.Entity.Envelope;
        if (original is null ? captured is not null :
            captured is null || ReferenceEquals(original, captured) ||
            original.EnvelopeCacheKey != captured.EnvelopeCacheKey || original.State != captured.State ||
            original.VersionTag != captured.VersionTag ||
            original.RevisionTimestampUtcMicroseconds != captured.RevisionTimestampUtcMicroseconds)
            throw new InvalidOperationException("A write snapshot must preserve identity and revision in its own envelope.");
        // A mutable application field cannot split the queue for a persisted key.
        if (!string.IsNullOrWhiteSpace(original?.EnvelopeCacheKey))
            snapshot = snapshot with { OrderingKey = original.EnvelopeCacheKey };
        if (snapshot.Bytes > _options.MaximumPendingBytes)
            throw new ArgumentException("The snapshot exceeds the entire write queue byte budget.", nameof(entity));

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(!_accepting, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (_pending.Count == _options.MaximumPending || snapshot.Bytes > _options.MaximumPendingBytes - _bytes)
                return false;

            var item = new Submission();
            Task previous = Task.CompletedTask;
            if (snapshot.OrderingKey is { } key)
            {
                if (_tails.TryGetValue(key, out var tail)) previous = tail.Settled;
                _tails[key] = item;
            }
            _bytes += snapshot.Bytes;
            _pending.Add(item);
            item.Settled = SaveAsync(item, snapshot, previous);
            completion = item.Result.Task;
            return true;
        }
    }

    private async Task SaveAsync(Submission item, WriteSnapshot<T> snapshot, Task previous)
    {
        // A failing predecessor still releases the key. A same-key follower never
        // occupies a writer slot while waiting for the preceding submission.
        await previous.ConfigureAwait(false);
        // Even the first embedded write can synchronously block on a durable flush.
        // Always leave the caller's thread before entering the repository.
        await _parallelism.WaitAsync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        T? saved = null;
        Exception? failure = null;
        try { saved = await _repository.SaveAsync(snapshot.Entity, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception error) { failure = error; }
        finally { _parallelism.Release(); }

        bool unchanged = false;
        if (failure is null)
        {
            // Read an application property outside the lock. Diagnostics cannot turn a
            // successfully completed write into an unobserved or failed submission.
            try { unchanged = EnvelopeWriteOutcome.IsNoChange(saved?.Envelope); }
            catch (Exception) { /* A custom repository may return an opaque entity. */ }
        }
        else
        {
            try { _options.OnFailure?.Invoke(failure); }
            catch (Exception) { /* A diagnostic callback cannot replace the actual save outcome. */ }
        }

        lock (_gate)
        {
            _pending.Remove(item);
            if (snapshot.OrderingKey is { } key && ReferenceEquals(_tails[key], item)) _tails.Remove(key);
            _bytes -= snapshot.Bytes;
            if (failure is null)
            {
                _succeeded++;
                if (unchanged) _unchanged++;
                item.Result.SetResult(saved!);
            }
            else
            {
                _failed++;
                item.Result.SetException(failure);
                // Observe ignored failures centrally. Awaiting still throws the original error.
                _ = item.Result.Task.Exception;
            }
        }
    }

    public ValueTask DrainAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) return new(Barrier().WaitAsync(cancellationToken));
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _accepting = false;
            return new(Barrier());
        }
    }

    private Task Barrier() => _pending.Count == 0 ? Task.CompletedTask :
        Task.WhenAll(_pending.Select(static item => item.Settled));
}
