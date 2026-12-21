using Idb.Diagnostics;
using System.Runtime.CompilerServices;
using Idb.Authentication;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Services;
using Idb.Libraries.Abstractions.Services.Indexes;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Core.Abstractions.Indexes;
using Idb.Core.Indexes;
using Idb.Libraries.Implementation.Indexes;
using Idb.Libraries.Implementation.Repositories;
using Idb.Libraries.Implementation.Serialization;

namespace Idb.Transport.Repositories;

/// <summary>
/// An online repository bound to one signed-in principal, with isolated or explicitly shared server data. Each API operation obtains an exclusive
/// server lease, validates a bounded snapshot or updates a key directory under that lease,
/// and closes the session. Independent clients serialize operations, never share indexes,
/// and retain exact revision preconditions on entities returned by earlier operations.
/// </summary>
public sealed partial class TcpRepository<TContract> : IEnvelopeMetadataRepository<TContract>, Idb.Libraries.Repositories.IRepositoryChangeNotifications, Idb.Libraries.Repositories.IRepositoryCachePartition, IAsyncDisposable
    where TContract : class, IStoredContract<TContract>
{
    private readonly TcpRepositoryOptions<TContract> _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly RepositoryKeyDirectory _directory = new();
    private readonly BoundTokenProvider? _tokens;
    private readonly IObjectSerializer<TContract> _serializer;
    private int _disposed;
    private string? _scopeIdentity;
    private AccountIdentity? _accountIdentity;

    private readonly IPropertyIndexFactory _indexFactory;

    public TcpRepository(TcpRepositoryOptions<TContract> options)
        : this(options, ManagedPropertyIndexFactory.Instance) { }

    internal TcpRepository(TcpRepositoryOptions<TContract> options, IPropertyIndexFactory indexFactory)
    {
        _indexFactory = indexFactory;
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var declaration = StorageAccessPolicy.Find<TContract>();
        _options = declaration is null ? options : options with
        {
            Connection = options.Connection with { RequiredStorageAccess = declaration.DeclarationId }
        };
        _serializer = options.ResolveSerializer();
        _tokens = options.Connection.AuthenticationMode == TcpStoreAuthenticationMode.Provider
            ? null : options.Connection.TokenProvider as BoundTokenProvider ?? new BoundTokenProvider(options.Connection.TokenProvider!);
        _accountIdentity = options.Connection.ExpectedAccountIdentity;
        _scopeIdentity = options.Connection.ExpectedScopeIdentity;
    }

    public ContractRepositoryType RepositoryType => ContractRepositoryType.Remote;
    public string RunningVersion => _options.Contract.ActiveVersion!;

    private async ValueTask<TcpEncodedEnvelopeStore> ConnectAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.AdmissionTimeout);
        await EnsureScopeAsync(deadline.Token).ConfigureAwait(false);
        var connection = _options.Connection with
        {
            TokenProvider = _tokens,
            ExpectedAccountIdentity = Volatile.Read(ref _accountIdentity),
            Telemetry = _options.Connection.Telemetry ?? _options.StoragePolicy.Telemetry,
            // Preserve the requested capabilities so a read-only principal can open a typed repository.
            RequiredCapabilities = _options.Connection.RequiredCapabilities
                | ((_options.Connection.RequiredCapabilities & EncodedStoreCapabilities.Write) != 0
                    ? EncodedStoreCapabilities.ReserveRevisions : EncodedStoreCapabilities.None),
            ExpectedScopeIdentity = Volatile.Read(ref _scopeIdentity) ?? _options.Connection.ExpectedScopeIdentity
        };
        var rejectedAttempts = 0;
        while (true)
        {
            try
            {
                var store = await TcpEncodedEnvelopeStore.ConnectAsync(connection, deadline.Token).ConfigureAwait(false);
                try { BindAccount(store.AccountIdentity); BindScope(store.ScopeIdentity); return store; }
                catch { await store.DisposeAsync().ConfigureAwait(false); throw; }
            }
            catch (RemoteStoreException exception) when (exception.Code == RemoteErrorCode.Busy)
            {
                // Only rejected session admission is retried. No operation has been dispatched.
                var delay = _options.AdmissionRetryPolicy.GetDelay(++rejectedAttempts, _options.BusyRetryDelay);
                TransportValidation.Duration(delay, nameof(ITcpAdmissionRetryPolicy));
                await Task.Delay(delay, deadline.Token).ConfigureAwait(false);
            }
        }
    }

    private void BindScope(string identity)
    {
        if (_options.Connection.RequiredStorageAccess is not null)
        {
            if (!ScopedEncodedStore.TryGetPrefix(identity + "x", out var prefix) || prefix != identity)
                throw new UnauthorizedAccessException("A declared repository requires a server-approved partition.");
            if (StorageAccessPolicy.Find<TContract>()?.Mode == Idb.Libraries.Abstractions.Attributes.StorageAccessMode.User)
            {
                var actor = CurrentAccount;
                if (identity != DataAccessScope.Partitioned(actor.Authority, actor.Subject).Identity)
                    throw new UnauthorizedAccessException("The data partition belongs to another account.");
            }
        }
        if (Interlocked.CompareExchange(ref _scopeIdentity, identity, null) is { } prior && prior != identity)
            throw new UnauthorizedAccessException("The server data scope changed. Create a new repository and cache for the newly approved scope.");
    }

    private void BindAccount(AccountIdentity? identity)
    {
        if (_options.Connection.AuthenticationMode != TcpStoreAuthenticationMode.Provider) return;
        if (identity is null) throw new UnauthorizedAccessException("A server-authenticated account is required.");
        if (Interlocked.CompareExchange(ref _accountIdentity, identity, null) is { } prior && prior != identity)
            throw new UnauthorizedAccessException("The repository belongs to another account. Create a new repository after switching accounts.");
    }

    private enum Access { Snapshot, Initialize, Keyed, UnindexedSnapshot }
    private readonly record struct PreparedSource(IEncodedEnvelopeStore Store, string? SnapshotCursor = null);
    private delegate ValueTask<PreparedSource> PrepareSource(TcpEncodedEnvelopeStore session, CancellationToken token);

    private ValueTask<TResult> WithRepositoryAsync<TResult>(
        Func<InterfaceRepositoryDb<TContract>, ValueTask<TResult>> operation, CancellationToken cancellationToken,
        PrepareSource? prepare = null, Access access = Access.Snapshot)
        => !DatabaseTelemetryOperation.IsEnabled(_options.Connection.Telemetry ?? _options.StoragePolicy.Telemetry)
            ? WithRepositoryAsyncUnobserved(operation, cancellationToken, prepare, access)
            : WithRepositoryAsyncObserved(operation, cancellationToken, prepare, access);

    private ValueTask<TResult> WithRepositoryAsyncObserved<TResult>(
        Func<InterfaceRepositoryDb<TContract>, ValueTask<TResult>> operation, CancellationToken cancellationToken,
        PrepareSource? prepare, Access access)
        => TransportTelemetry.ObserveAsync(_options.Connection.Telemetry ?? _options.StoragePolicy.Telemetry, DatabaseComponent.TcpRepository, DatabaseOperation.Execute,
                () => WithRepositoryAsyncUnobserved(operation, cancellationToken, prepare, access), log: true, bytes: 0);

    private async ValueTask<TResult> WithRepositoryAsyncUnobserved<TResult>(
        Func<InterfaceRepositoryDb<TContract>, ValueTask<TResult>> operation, CancellationToken cancellationToken,
        PrepareSource? prepare, Access access)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!await _gate.WaitAsync(_options.AdmissionTimeout, cancellationToken).ConfigureAwait(false))
            throw new TimeoutException("Timed out waiting for another local repository operation.");
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await using var session = await ConnectAsync(cancellationToken).ConfigureAwait(false);
            var encryption = _options.ScopedKeys is null ? null
                : await BindEncryptionAsync(session.ScopeIdentity, cancellationToken).ConfigureAwait(false);
            var source = prepare is null ? new PreparedSource(session) : await prepare(session, cancellationToken).ConfigureAwait(false);
            var operationOptions = _options with { Connection = _options.Connection with { Limits = session.Limits } };
            operationOptions.Validate();
            var policy = _options.StoragePolicy with
            {
                Telemetry = _options.StoragePolicy.Telemetry ?? _options.Connection.Telemetry,
                RaiseNotifications = false, WatchStorageChanges = false, HydrateOnInitialize = true,
                DurabilityMode = StorageDurabilityMode.Durable
            };
            var identity = _options.StorageIdentityFactory ?? new RemoteIdentity(_options.Contract);
            IEnvelopeLifecycle<TContract> lifecycle = _options.RecordProjection is not null
                ? new RecordViewLifecycle<TContract>(_options.Contract, identity, _options.RuntimeTypes, _options.RecordSync)
                : new EnvelopeLifecycle<TContract>(() => new FileObjectEnvelope<TContract>(_options.Contract)
            {
                EnvelopeCacheKey = string.Empty, VersionTag = _options.Contract.ActiveVersion!
            }, identity, encryption?.Encryptor ?? _options.Encryptor,
                key => StorageEncryptionContext.Create(_options.Contract, "tcp-repository-v1:" + _options.Connection.StoreAlias, key),
                _options.StoragePolicy.EncryptedFieldWrites);
            var keyed = access == Access.Keyed;
            var needsIndexes = !keyed && access != Access.UnindexedSnapshot;
            var indexed = SearchIndexMetadata.HasIndexes(typeof(TContract));
            var directory = _options.UseChangeTrackingForKeyedOperations
                && (access is Access.Initialize or Access.Keyed || source.SnapshotCursor is not null)
                && _directory.Supported(source.Store) ? _directory : null;
            if (access == Access.Initialize) _directory.Clear();
            var envelopes = new RemoteEnvelopeRepository<TContract>(operationOptions, source.Store, encryption ?? _serializer,
                lifecycle, identity, ReadFreshPhysicalAsync, directory, source.SnapshotCursor, keyed && indexed);
            IIndexManager<TContract> indexes = indexed && needsIndexes
                ? new SearchIndexManager<TContract>(envelopes, policy, null, _indexFactory) : new PassthroughIndexManager<TContract>(envelopes);
            using var repository = new InterfaceRepositoryDb<TContract>(indexes, _options.Contract, policy,
                lifecycle, envelopes, StorageDurabilityMode.Durable);
            try
            {
                // Finish mutable directory work on the caller's token before starting an
                // index bootstrap, which can outlive a cancelled wait for initialization.
                if (directory is not null) await envelopes.InitializeAsync(cancellationToken).ConfigureAwait(false);
                await repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
                return await operation(repository).ConfigureAwait(false);
            }
            finally
            {
                if (indexes is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                else if (indexes is IDisposable disposable) disposable.Dispose();
            }
        }
        finally { _gate.Release(); }
    }

    private ValueTask<TContract?> ReadFreshPhysicalAsync(string key, CancellationToken token)
        => WithRepositoryAsync(async repository =>
        {
            await foreach (var entity in repository.QueryManyByStorageKeyAsync(key, token).ConfigureAwait(false))
                if (entity.Envelope?.EnvelopeCacheKey == key) return entity;
            return null;
        }, token, access: Access.Keyed);

    private async IAsyncEnumerable<T> StreamAsync<T>(
        Func<InterfaceRepositoryDb<TContract>, IAsyncEnumerable<T>> operation,
        [EnumeratorCancellation] CancellationToken cancellationToken, Access access = Access.Snapshot)
    {
        // Release the store before handing control to an arbitrary application/UI enumerator.
        var snapshot = await WithRepositoryAsync(async repository =>
        {
            var result = new List<T>();
            await foreach (var item in operation(repository).WithCancellation(cancellationToken).ConfigureAwait(false))
                result.Add(item);
            return result;
        }, cancellationToken, access: access).ConfigureAwait(false);
        foreach (var item in snapshot)
        { cancellationToken.ThrowIfCancellationRequested(); yield return item; }
    }

    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        => _ = await WithRepositoryAsync(_ => ValueTask.FromResult(true), cancellationToken, access: Access.Initialize).ConfigureAwait(false);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var subscriptions = _changeSubscriptions.Values.ToArray();
        foreach (var subscription in subscriptions) subscription.Dispose();
        foreach (var subscription in subscriptions)
            try { await subscription.Drained.ConfigureAwait(false); } catch (Exception) { /* Reported by subscription.Completion. */ }
        await _gate.WaitAsync().ConfigureAwait(false);
        _directory.Clear();
        _gate.Release();
    }

    private sealed class RemoteIdentity(IDbContractConfigDto<TContract> config) : IEnvelopeStorageIdentityFactory<TContract>
    {
        public StorageObjectCardinality ObjectCardinality => config.ObjectCardinality;
        public void InitEnvelope(IObjectEnvelope<TContract> envelope)
        {
            if (string.IsNullOrWhiteSpace(envelope.EnvelopeCacheKey))
                envelope.EnvelopeCacheKey = ObjectCardinality == StorageObjectCardinality.Single
                    ? config.ContractName : Guid.CreateVersion7().ToString("N");
            envelope.Location = envelope.EnvelopeCacheKey;
        }
    }

    private AccountIdentity CurrentAccount => _tokens?.Identity ?? Volatile.Read(ref _accountIdentity)
        ?? throw new UnauthorizedAccessException("A server-authenticated account is required.");
}
