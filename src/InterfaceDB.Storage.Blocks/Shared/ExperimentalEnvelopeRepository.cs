// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Repositories.Reporting;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Adapters.Embedded;

internal sealed record StoreFormat(ContractRepositoryType Kind, string Directory, string FileName, string Context);

internal sealed record StoreBinding<TRecord>(StoreFormat Format, int MaximumBatchRecords, int MaximumBatchBytes, int IndexedReadKeys,
    Func<string, ValueTask<IRecordSession<TRecord>>> Open, Func<TRecord, (string Key, byte[] Payload)> Unpack);

internal sealed class ExperimentalEnvelopeRepository<T, TRecord> : IEnvelopeRepository<T>, IBatchedEnvelopeRepository<T>,
    IPhysicalEnvelopeLookup, ICachedEnvelopeSource<T>, ICommittedEnvelopeSnapshotSource<T>,
    IEnvelopeRepositoryInitializationStream<T>, IIndexedReadWindow, IConditionalBatchStorage, IReportSource<T>, IRepositoryReadProfile, IStorageCommitBarrier, IAsyncDisposable
    where T : class, IStoredContract<T>
{
    private readonly EmbeddedRepository<T, TRecord> _embedded;
    internal IScalarSnapshotCache<T>? CacheCopies { init => _embedded.CacheCopies = value; }
    private readonly StoreBinding<TRecord> _binding;
    private readonly StoragePolicy _policy;
    private readonly string _root;
    private readonly object _sync = new();
    private readonly IndexedReadWindow _window;
    private readonly RecordProtection<T>? _protection;
    private readonly EnvelopeWriteCoordinator<T> _revisions;
    private ExperimentalEmbeddedSession<TRecord>? _session;
    private Task? _initialization, _hydration, _disposal;
    private int _disposed;
    private ExperimentalEmbeddedSession<TRecord> Session => _session ?? throw new InvalidOperationException("Repository is not initialized.");
    public IReaderAndWriter<T> ReaderAndWriter { get; }

    public ValueTask FlushCommitsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return Session.FlushCommitsAsync(cancellationToken);
    }
    RepositoryPlacement IRepositoryReadProfile.Placement => RepositoryPlacement.Local;
    StorageObjectCacheMode? IRepositoryReadProfile.ObjectCacheMode => _policy.ObjectCacheMode;
    // Never let a host reuse an earlier answer in place of a live witness check.
    bool IRepositoryReadProfile.SupportsDetachedReads => _protection is null;

    internal ExperimentalEnvelopeRepository(IDbContractConfigDto<T> config, StoragePolicy policy, StoreBinding<TRecord> binding,
        IObjectSerializer<T> serializer, IEnvelopeLifecycle<T> lifecycle, IEnvelopeStorageIdentityFactory<T> identities,
        IEnvelopeDictionaryCacheManager<string, IObjectEnvelope<T>> envelopes, Func<IObjectEnvelope<T>> envelopeFactory,
        IWriteConflictStrategy<T>? conflicts, RelationshipPublication<T>? publication)
    {
        (_binding, _policy) = (binding, policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.DataRoot);
        if (string.IsNullOrWhiteSpace(config.ActiveVersion) || Path.GetFileName(config.ActiveVersion) != config.ActiveVersion
            || config.ActiveVersion is "." or "..")
            throw new ArgumentException("Experimental storage requires a single version directory name.");
        _root = Path.Combine(Path.GetFullPath(config.DataRoot), binding.Format.Directory, config.ActiveVersion);
        byte[] Context(string key) => serializer is IContextualObjectSerializer<T>
            ? StorageEncryptionContext.Create(config, binding.Format.Context, key) : [];
        _revisions = new(_root, serializer, lifecycle, conflicts, null, Context);
        _window = new(serializer is IRotationAwareObjectSerializer<T> ? null : serializer as IParallelEnvelopeDecoder,
            lifecycle as IParallelEnvelopeLifecycle,
            policy.HardwareProfile == StorageHardwareProfile.LowMemory ? Math.Min(64, binding.IndexedReadKeys) : binding.IndexedReadKeys,
            policy.NormalizedReadConcurrency, policy.ReadExecutionPolicy);
        _protection = RecordProtection<T>.For(config, binding.Format.Context, policy);
        _embedded = new($"{binding.Format.Kind} (experimental)", () => Session, InitializeAsync,
            binding.Unpack, config, policy, serializer, lifecycle, identities,
            envelopes, envelopeFactory, _window, _revisions, _protection, null,
            "Historical edit leases are not implemented by the experimental provider.", Context)
        { LinkedReads = publication };
        publication?.Bind(this, () => { ThrowIfDisposed(); Session.ThrowIfUnavailable(); });
        ReaderAndWriter = new ReaderWriter(this);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    private ValueTask InitializeAsync(bool hydrate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        _protection?.ThrowIfFaulted();
        _session?.ThrowIfUnavailable();
        lock (_sync)
        {
            ThrowIfDisposed();
            var initialized = _initialization ??= OpenAsync();
            var task = hydrate ? _hydration ??= HydrateAsync(initialized) : initialized;
            return new(task.WaitAsync(token));
        }
    }

    private async Task OpenAsync()
    {
        var versionParent = Path.GetDirectoryName(_root)!;
        if (!File.Exists(Path.Combine(_root, _binding.Format.FileName)) && Directory.Exists(versionParent)
            && Directory.EnumerateDirectories(versionParent).Any(other =>
                !string.Equals(Path.GetFullPath(other), _root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                && File.Exists(Path.Combine(other, _binding.Format.FileName))))
            throw new NotSupportedException("Another contract version exists. Automatic upgrades are not implemented; refusing to open an empty replacement.");
        var store = new ExperimentalEmbeddedSession<TRecord>(await _binding.Open(_root).ConfigureAwait(false));
        try
        {
            var inventory = await store.GetKeyInventoryAsync().ConfigureAwait(false);
            _window.ObserveSize(inventory.MaximumFrameBytes);
            foreach (var key in inventory.Keys) _embedded.CacheEnvelopeSkeleton(key);
            _session = store;
        }
        catch { await store.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private async Task HydrateAsync(Task initialized)
    {
        await initialized.ConfigureAwait(false);
        await _embedded.HydrateAsync().ConfigureAwait(false);
    }

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default) => InitializeAsync(_policy.HydrateOnInitialize, cancellationToken);
    public bool Exists(string storageKey) => _embedded.Exists(storageKey);
    public bool TryGet(string storageKey, out IReadOnlyList<IObjectEnvelope<T>> envelopes) => _embedded.TryGet(storageKey, out envelopes);
    public ValueTask<bool> ExistsPhysicalAsync(string key, CancellationToken cancellationToken = default) => _embedded.ExistsPhysicalAsync(key, cancellationToken);
    public IAsyncEnumerable<IObjectEnvelope<T>> GetAsync(string key, CancellationToken cancellationToken = default) => _embedded.GetAsync(key, cancellationToken);
    public ValueTask<IObjectEnvelope<T>?> GetPhysicalAsync(string key, CancellationToken cancellationToken = default) => _embedded.GetPhysicalAsync(key, cancellationToken);
    public ValueTask<IReadOnlyList<IObjectEnvelope<T>>> GetPhysicalManyAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken = default)
        => _embedded.GetPhysicalManyAsync(keys, cancellationToken);
    public IAsyncEnumerable<IObjectEnvelope<T>> EnumerateAsync(CancellationToken cancellationToken = default) => _embedded.EnumerateAsync(cancellationToken);
    bool IReportSource<T>.SupportsReportScan => true;
    IAsyncEnumerable<T> IReportSource<T>.ScanForReportAsync(CancellationToken cancellationToken) => _embedded.ScanForReportAsync(cancellationToken);
    IAsyncEnumerable<InitialIndexRow<T>>? IEnvelopeRepositoryInitializationStream<T>.TryInitializeIndex(CancellationToken token)
        => _embedded.TryInitializeIndex(token);

    public IAsyncEnumerable<IObjectEnvelope<T>> InitializeAndEnumerateAsync(CancellationToken cancellationToken = default) => _embedded.InitializeAndEnumerateAsync(cancellationToken);
    public IAsyncEnumerable<IObjectEnvelope<T>> EnumerateByImplementationTypeAsync<TImplementation>(CancellationToken cancellationToken = default)
        where TImplementation : class, T => _embedded.EnumerateByImplementationTypeAsync<TImplementation>(cancellationToken);
    public ValueTask<T> WriteAsync(T contractInstance, CancellationToken cancellationToken = default) => _embedded.WriteAsync(contractInstance, cancellationToken);
    public ValueTask<IReadOnlyList<T>> WriteManyAsync(IEnumerable<T> instances, CancellationToken cancellationToken = default)
        => _embedded.WriteManyAsync(instances, cancellationToken);
    public ValueTask<bool> DeleteAsync(T instance, CancellationToken cancellationToken = default) => _embedded.DeleteAsync(instance, cancellationToken);
    public IEnumerable<KeyValuePair<string, T>> EnumerateCachedObjects()
    {
        ThrowIfDisposed();
        _session?.ThrowIfUnavailable();
        return _embedded.EnumerateCachedObjects();
    }
    public bool IsolatesCachedReads => true;
    int IIndexedReadWindow.MaximumKeys => _window.MaximumKeys;
    int IConditionalBatchStorage.MaximumConditionalBatchSize => _binding.MaximumBatchRecords;
    int IConditionalBatchStorage.MaximumConditionalBatchBytes => _binding.MaximumBatchBytes;
    public ValueTask<ICommittedEnvelopeSnapshot<T>?> CaptureCommittedAsync(IObjectEnvelope<T> identity, int maximumBytes, CancellationToken cancellationToken = default)
        => _embedded.CaptureCommittedAsync(identity, maximumBytes, cancellationToken);
    public IContractSubscription SubscribeToAdded(Func<IObjectEnvelope<T>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null) => _embedded.SubscribeToAdded(handler, keepAlive);
    public IContractSubscription SubscribeToRemoved(Func<IObjectEnvelope<T>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null) => _embedded.SubscribeToRemoved(handler, keepAlive);
    public IContractSubscription SubscribeToStored(Func<IObjectEnvelope<T>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null) => _embedded.SubscribeToStored(handler, keepAlive);
    public IContractSubscription SubscribeToDeleted(Func<IObjectEnvelope<T>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null) => _embedded.SubscribeToDeleted(handler, keepAlive);
    public ValueTask ContractAdded(IObjectEnvelope<T> value, CancellationToken cancellationToken = default) => _embedded.ContractAdded(value, cancellationToken);
    public ValueTask ContractRemoved(IObjectEnvelope<T> value, CancellationToken cancellationToken = default) => _embedded.ContractRemoved(value, cancellationToken);
    public ValueTask ContractStored(IObjectEnvelope<T> value, CancellationToken cancellationToken = default) => _embedded.ContractStored(value, cancellationToken);
    public ValueTask ContractDeleted(IObjectEnvelope<T> value, CancellationToken cancellationToken = default) => _embedded.ContractDeleted(value, cancellationToken);

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposal is not null) return new(_disposal);
            Volatile.Write(ref _disposed, 1);
            return new(_disposal = DisposeCoreAsync(_initialization, _hydration));
        }
    }

    private async Task DisposeCoreAsync(Task? initialization, Task? hydration)
    {
        try
        {
            if (initialization is not null) await initialization.ConfigureAwait(false);
            if (hydration is not null) await hydration.ConfigureAwait(false);
        }
        finally
        {
            _embedded.Dispose();
            if (_session is not null) await _session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class ReaderWriter : IReaderAndWriter<T>
    {
        public ReaderWriter(ExperimentalEnvelopeRepository<T, TRecord> owner) { Reader = new ObjectReader(owner); Writer = new ObjectWriter(owner); }
        public IObjectReader<T> Reader { get; }
        public IObjectWriter<T> Writer { get; }
        private sealed class ObjectReader(ExperimentalEnvelopeRepository<T, TRecord> owner) : IObjectReader<T>
        {
            public async Task<T> ReadAsync(FileInfo file, CancellationToken cancellationToken = default)
                => (await owner.GetPhysicalAsync(Path.GetFileNameWithoutExtension(file.Name), cancellationToken).ConfigureAwait(false))?.ObjectInstance
                    ?? throw new FileNotFoundException("Record was not found.", file.FullName);
        }
        private sealed class ObjectWriter(ExperimentalEnvelopeRepository<T, TRecord> owner) : IObjectWriter<T>, IRevisionFloor
        {
            long IRevisionFloor.ReadRevisionFloor() => owner._revisions.ReadRevisionFloor();
            public ValueTask<T> WriteAsync(T instance, CancellationToken cancellationToken = default) => owner.WriteAsync(instance, cancellationToken);
            public ValueTask<IReadOnlyList<T>> WriteManyAsync(IEnumerable<T> instances, CancellationToken cancellationToken = default) => owner.WriteManyAsync(instances, cancellationToken);
        }
    }
}
