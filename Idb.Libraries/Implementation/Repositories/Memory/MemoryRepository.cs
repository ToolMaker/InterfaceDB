// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Memory;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Repositories.Reporting;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Adapters.Memory;

/// <summary>Process-local storage behind the standard repository facade and index manager.</summary>
internal sealed partial class MemoryRepository<T> : IEnvelopeRepository<T>, IPhysicalEnvelopeLookup, IFirstKeyReader<T>,
    IReaderAndWriter<T>, IObjectReader<T>, IObjectWriter<T>, IEnvelopeDeleteWriter<T>,
    ICommittedEnvelopeSnapshotSource<T>, ICachedEnvelopeSource<T>, IBatchedEnvelopeRepository<T>,
    IReportSource<T>, IMemoryRepositoryControl<T>, IRepositoryAccessGuard, IDisposable, IAsyncDisposable
    where T : class, IStoredContract<T>
{
    private readonly object _lifetime = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly IEnvelopeLifecycle<T> _lifecycle;
    private readonly IEnvelopeStorageIdentityFactory<T> _identity;
    private readonly IRevisionTimestampGenerator _clock;
    private readonly EnvelopeWriteCoordinator<T> _revisions;
    private readonly Func<string, CancellationToken, ValueTask<T?>> _readCurrent;
    private readonly StoragePolicy _policy;
    private readonly MemoryRepositoryOptions _options;
    private readonly IReadOnlyList<IMemoryBacking<T>> _targets;
    private readonly MemoryCodec<T> _codec;
    private readonly IScalarReadCopies<T>? _readCopies;
    private readonly MemoryDelivery<T> _delivery;
    private readonly ICacheGeneration _generation;
    private readonly ContractPubSubHub<T> _events;
    private readonly RelationshipPublication<T> _publication;
    private readonly IResidentStoreFactory _storage;
    private MemoryCatalog<T>? _catalog;
    private Task? _loading;
    private Task? _closing;
    private volatile Exception? _publicationFailure;
    private volatile bool _closed;

    internal MemoryRepository(IDbContractConfigDto<T> config, StoragePolicy policy, MemoryRepositoryOptions options,
        IEnvelopeLifecycle<T> lifecycle, IEnvelopeStorageIdentityFactory<T> identity, IObjectSerializer<T> serializer,
        IRevisionTimestampGenerator clock, ICacheGeneration generation, RelationshipPublication<T> publication,
        IReadOnlyList<IMemoryBacking<T>> targets, IWriteConflictStrategy<T>? conflicts, IResidentStoreFactory storage,
        IScalarReadCopies<T>? readCopies = null)
    {
        _policy = policy;
        _options = options;
        _storage = storage;
        _readCopies = readCopies;
        _lifecycle = lifecycle;
        _identity = identity;
        _clock = clock;
        _readCurrent = ReadCurrentAsync;
        _generation = generation;
        _publication = publication;
        _targets = targets;
        _codec = new(config, policy, lifecycle, serializer, identity);
        _delivery = new(options, targets, policy.Telemetry);
        _events = new(policy.Telemetry, _delivery.Origin);
        if (conflicts is { HistoryRequirement: not WriteHistoryRequirement.None })
            throw new NotSupportedException("This conflict strategy requires retained history.");
        _revisions = new(clock, serializer, lifecycle, conflicts, contextFactory: _codec.Context);
        _publication.Bind(this, EnsureReadable);
        if (targets.Count == 0) _catalog = CreateCatalog();
    }

    public MemoryWriteMode Mode => _options.Mode;
    public MemoryRepositoryStatus Status
    {
        get
        {
            var (count, bytes) = Volatile.Read(ref _catalog)?.State ?? default;
            var delivery = _delivery.State;
            return new(count, bytes, delivery.Count, delivery.Bytes,
                delivery.Faulted || _publicationFailure is not null || Volatile.Read(ref _loading)?.IsFaulted == true, _targets.Count);
        }
    }
    public Guid? SnapshotId => _closed || _publicationFailure is not null || Volatile.Read(ref _catalog) is null || _delivery.State.Faulted
        ? null : _generation.Current;

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureReadable();
        if (Volatile.Read(ref _catalog) is not null) return ValueTask.CompletedTask;
        lock (_lifetime)
        {
            EnsureReadable();
            var load = _loading ??= LoadAsync();
            return new(load.WaitAsync(cancellationToken));
        }
    }

    private async Task LoadAsync()
    {
        var staged = CreateCatalog();
        await staged.LoadAsync(_targets, CancellationToken.None).ConfigureAwait(false);
        Volatile.Write(ref _catalog, staged);
    }

    bool IRepositoryAccessGuard.CanReuseIndexedCandidates => SnapshotId.HasValue;
    void IRepositoryAccessGuard.BeforeIndexedRead() => EnsureReadable();
    void IRepositoryAccessGuard.BeforeMutation() => _delivery.Guard();

    private void EnsureReadable()
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        ThrowIfPublicationFailed(_publicationFailure);
        if (Mode == MemoryWriteMode.WriteThrough) _delivery.Check();
    }

    private static void ThrowIfPublicationFailed(Exception? failure)
    {
        if (failure is not null)
            throw new InvalidOperationException("Memory publication failed. Reconcile and reopen the repository.", failure);
    }

    private MemoryCatalog<T> CreateCatalog() => new(_options, _codec, _clock, _storage.Create<MemoryRecord<T>>());

    private MemoryCatalog<T> Catalog
    {
        get
        {
            EnsureReadable();
            return Volatile.Read(ref _catalog)
                ?? throw new InvalidOperationException("Initialize the memory repository before synchronous lookup.");
        }
    }

    public bool Exists(string storageKey) => Catalog.Exists(storageKey);

    public bool TryGet(string storageKey, out IReadOnlyList<IObjectEnvelope<T>> envelopes)
    {
        envelopes = Catalog.Select(storageKey).Select(row => row.Read(_readCopies).Envelope!).ToArray();
        return envelopes.Count != 0;
    }

    public async ValueTask<bool> ExistsPhysicalAsync(string physicalKey, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return Catalog.Find(physicalKey) is not null;
    }

    public async ValueTask<IObjectEnvelope<T>?> GetPhysicalAsync(string physicalStorageKey,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return Catalog.Find(physicalStorageKey)?.Read(_readCopies).Envelope;
    }

    public async ValueTask<IReadOnlyList<IObjectEnvelope<T>>> GetPhysicalManyAsync(
        IReadOnlyList<string> physicalStorageKeys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(physicalStorageKeys);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<IObjectEnvelope<T>>(physicalStorageKeys.Count);
        foreach (var key in physicalStorageKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Catalog.Find(key) is { } row) result.Add(row.Read(_readCopies).Envelope!);
        }
        return result;
    }

    ValueTask<T?> IFirstKeyReader<T>.ReadFirstAsync(string key, CancellationToken token)
    {
        // Use the already loaded catalog directly. Keep the original async path
        // for first load and cancellation, including its exception semantics.
        if (Volatile.Read(ref _catalog) is not { } catalog || token.IsCancellationRequested)
            return ReadAfterLoadAsync(key, token);
        try
        {
            return ValueTask.FromResult(ReadFirst(catalog, key, token));
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<T?>(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            return ValueTask.FromException<T?>(ex);
        }
    }

    private async ValueTask<T?> ReadAfterLoadAsync(string key, CancellationToken token)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        return ReadFirst(Catalog, key, token);
    }

    private T? ReadFirst(MemoryCatalog<T> catalog, string key, CancellationToken token)
    {
        EnsureReadable();
        var row = catalog.SelectFirst(key);
        if (row is null) return null;
        token.ThrowIfCancellationRequested();
        EnsureReadable();
        return row.Read(_readCopies);
    }

    public async IAsyncEnumerable<IObjectEnvelope<T>> GetAsync(string storageKey,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in Catalog.Select(storageKey))
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureReadable();
            yield return row.Read(_readCopies).Envelope!;
        }
    }

    public async IAsyncEnumerable<IObjectEnvelope<T>> EnumerateAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in Catalog.Capture())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureReadable();
            yield return row.Read(_readCopies).Envelope!;
        }
    }

    public async IAsyncEnumerable<IObjectEnvelope<T>> EnumerateByImplementationTypeAsync<TImplementation>(
        [EnumeratorCancellation] CancellationToken cancellationToken = default) where TImplementation : class, T
    {
        await foreach (var envelope in EnumerateAsync(cancellationToken).ConfigureAwait(false))
            if (ContractInstance<T>.Is<TImplementation>(envelope.ObjectInstance)) yield return envelope;
    }

    public bool SupportsReportScan => true;
    public async IAsyncEnumerable<T> ScanForReportAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in Catalog.Capture())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureReadable();
            yield return row.Read(cache: false);
        }
    }

    public bool IsolatesCachedReads => true;
    public IEnumerable<KeyValuePair<string, T>> EnumerateCachedObjects()
    {
        foreach (var row in Catalog.Capture())
            if (row.HasCachedObject && ReferenceEquals(Catalog.Find(row.Key), row))
                yield return new(row.Key, row.Read(cache: false));
    }

    public async ValueTask<ICommittedEnvelopeSnapshot<T>?> CaptureCommittedAsync(IObjectEnvelope<T> identity,
        int maximumBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var row = Catalog.Find(identity.EnvelopeCacheKey);
        if (row?.Snapshot.ByteLength > maximumBytes)
            throw new InvalidDataException("Memory record exceeds the notification snapshot limit.");
        return row?.Snapshot;
    }

    public IReaderAndWriter<T> ReaderAndWriter => this;
    public IObjectReader<T> Reader => this;
    public IObjectWriter<T> Writer => this;
    Task<T> IObjectReader<T>.ReadAsync(FileInfo file, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Memory records have no file. Use a repository key.");

    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        _delivery.Guard();
        if (Volatile.Read(ref _loading) is { } load)
            await load.WaitAsync(cancellationToken).ConfigureAwait(false);
        // Capture the delivery boundary under the writer gate, then let new writers proceed.
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        ValueTask flush;
        Exception? publicationFailure;
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            publicationFailure = _publicationFailure;
            flush = _delivery.FlushAsync(false, cancellationToken);
        }
        finally { _writer.Release(); }
        await flush.ConfigureAwait(false);
        ThrowIfPublicationFailed(publicationFailure);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    public ValueTask DisposeAsync()
    {
        _delivery.Guard();
        lock (_lifetime)
        {
            if (_closed) return new(_closing ?? Task.CompletedTask);
            _closed = true;
            return new(_closing = CloseAsync());
        }
    }

    private async Task CloseAsync()
    {
        try
        {
            if (_loading is { } loading)
                await loading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await _writer.WaitAsync().ConfigureAwait(false);
            try { await _delivery.FlushAsync(true, CancellationToken.None).ConfigureAwait(false); }
            finally { _writer.Release(); }
        }
        catch (MemoryPersistenceException error)
        {
            // A previously unobserved delivery failure must reach the caller. DI may stop
            // disposal on the first exception, so release the exclusively owned stores first.
            List<Exception>? failures = null;
            foreach (var target in _targets)
            {
                try { await target.ReleaseOnShutdownFailureAsync().ConfigureAwait(false); }
                catch (Exception release) { (failures ??= [error]).Add(release); }
            }
            if (failures is not null) throw new AggregateException(failures);
            throw;
        }
        finally
        {
            _events.Dispose();
            Volatile.Read(ref _catalog)?.Clear();
        }
    }
}
