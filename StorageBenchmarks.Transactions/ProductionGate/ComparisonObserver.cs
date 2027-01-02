// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Security.Cryptography;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Development.Benchmarks.Transactions.ProductionGate;

// Fixture-owned state spans reopen, but each new repository gets new disposable subscriptions.
internal interface IComparisonObserver
{
    IDatabaseTelemetry? Telemetry { get; }
    IEncryptor? Encryptor { get; }
    ValueTask AttachAsync(IContractPubSubService<IProductionGateRecord> storage,
        IRepositoryNotifications<IProductionGateRecord> notifications,
        IEnvelopeStorageChangeSource<IProductionGateRecord>? watcher);
    ValueTask DrainAsync();
    ValueTask DetachAsync();
}

internal readonly record struct EventDigest(long Count, long Checksum)
{
    internal static EventDigest From(IEnumerable<GateRecord> rows)
    {
        long count = 0, checksum = 0;
        foreach (var row in rows) { count++; checksum += row.MaterializedChecksum; }
        return new(count, checksum);
    }
}

internal sealed record ExpectedEvents(EventDigest Created, EventDigest Changed, EventDigest Deleted);

internal sealed class ComparisonObserver(ComparisonFeatures features) : IComparisonObserver, IAsyncDisposable
{
    private readonly TemporaryKey? _key = features.Encryption ? new() : null;
    private readonly ComparisonTelemetry? _telemetry = features.Metrics || features.Traces ? new(features) : null;
    private readonly List<IContractSubscription> _storage = [];
    private readonly List<IRepositorySubscription> _notifications = [];
    private readonly EventCounter _created = new(), _changed = new(), _deleted = new();
    private long _stored, _added, _removed;
    private IEnvelopeStorageChangeSource<IProductionGateRecord>? _watcher;
    private long _watcherChanges, _watcherErrors;
    private double _drainMs;
    private int _registrations;
    private IEncryptor? _encryptor;
    public IDatabaseTelemetry? Telemetry => _telemetry?.Source;
    public IEncryptor? Encryptor => _key is null ? null : _encryptor ??= new AesGcmEncryptor(_key);

    public async ValueTask AttachAsync(IContractPubSubService<IProductionGateRecord> storage,
        IRepositoryNotifications<IProductionGateRecord> notifications,
        IEnvelopeStorageChangeSource<IProductionGateRecord>? watcher)
    {
        if (features.Watchers)
        {
            _watcher = watcher ?? throw new InvalidOperationException("A File change source is required.");
            _watcher.Changed += OnFileChanged;
        }
        if (features.StorageEvents)
        {
            _storage.Add(storage.SubscribeToStored(_ => { Interlocked.Increment(ref _stored); return default; }));
            _storage.Add(storage.SubscribeToAdded(_ => { Interlocked.Increment(ref _added); return default; }));
            _storage.Add(storage.SubscribeToDeleted(_ => { Interlocked.Increment(ref _removed); return default; }));
        }
        if (features.Notifications)
        {
            _notifications.Add(notifications.SubscribeCreated(_created.Add));
            _notifications.Add(notifications.SubscribeChanged(change => _changed.Add(change.Entity), _ => true));
            _notifications.Add(notifications.SubscribeDeleted(_deleted.Add));
            foreach (var sub in _notifications) await sub.Ready.WaitAsync(TimeSpan.FromSeconds(30));
        }
        _registrations++;
    }

    private ValueTask OnFileChanged(EnvelopeStorageChange change)
    {
        if (change.Error is not null || change.ChangeType == EnvelopeStorageChangeType.Error)
            Interlocked.Increment(ref _watcherErrors);
        else
            Interlocked.Increment(ref _watcherChanges);
        return default;
    }

    public async ValueTask DrainAsync()
    {
        if (_notifications.Count == 0) return;
        var start = Stopwatch.GetTimestamp();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var sub in _notifications)
        {
            await sub.WaitForIdleAsync(limit.Token);
            if (sub.IsDisposed || sub.Completion.IsCompleted)
                throw new InvalidDataException("Repository subscriber stopped before all callbacks finished.");
        }
        _drainMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    public async ValueTask DetachAsync()
    {
        try
        {
            await DrainAsync();
            if (_storage.Any(sub => sub.IsDisposed))
                throw new InvalidDataException("A storage listener detached early.");
        }
        finally
        {
            if (_watcher is not null) _watcher.Changed -= OnFileChanged;
            _watcher = null;
            foreach (var sub in _notifications) sub.Dispose();
            foreach (var sub in _storage) sub.Dispose();
            _notifications.Clear();
            _storage.Clear();
        }
    }

    internal object Verify(string engine, string cache, ExpectedEvents expected)
    {
        if (_watcherErrors != 0)
            throw new InvalidDataException($"File watcher reported {_watcherErrors} errors.");
        var actual = new ExpectedEvents(_created.Read(), _changed.Read(), _deleted.Read());
        if (features.Notifications && actual != expected)
            throw new InvalidDataException($"Subscriber count or full-object checksum mismatch. Expected {expected}. Received {actual}.");
        if (features.StorageEvents)
        {
            // File watchers can legitimately report a local write more than once.
            bool Matches(long observed, long wanted) => features.Watchers ? observed >= wanted : observed == wanted;
            if (!Matches(_stored, expected.Created.Count + expected.Changed.Count)
                || !Matches(_added, expected.Created.Count) || !Matches(_removed, expected.Deleted.Count))
                throw new InvalidDataException($"Storage event mismatch. Stored {_stored}, added {_added}, deleted {_removed}.");
        }
        return new
        {
            Engine = engine, Cache = cache, Effective = features, RepositoryOpens = _registrations,
            WatcherChanges = _watcherChanges, WatcherErrors = _watcherErrors,
            StorageEvents = new { Stored = _stored, Added = _added, Deleted = _removed },
            RepositoryEvents = actual, ExpectedEvents = expected, SubscriberDrainMs = _drainMs,
            Telemetry = _telemetry?.Verify()
        };
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_telemetry is not null) await _telemetry.DisposeAsync();
        }
        finally { _key?.Dispose(); }
    }

    private sealed class EventCounter
    {
        private long _count, _checksum;
        internal ValueTask Add(IProductionGateRecord row)
        {
            var hash = GateRecordMaterialization.Checksum(row.Id, row.Name, row.Age, row.Role, row.Content, row.Revision);
            Interlocked.Add(ref _checksum, hash);
            Interlocked.Increment(ref _count);
            return default;
        }
        internal EventDigest Read() => new(Interlocked.Read(ref _count), Interlocked.Read(ref _checksum));
    }
}

// One fresh key for the lifetime of one disposable store, including its reopen checks.
internal sealed class TemporaryKey : IKeyProvider, IDisposable
{
    private readonly byte[] _bytes = RandomNumberGenerator.GetBytes(32);
    public ReadOnlyMemory<byte> GetCurrentKey() => _bytes;
    public void Dispose() => CryptographicOperations.ZeroMemory(_bytes);
}
