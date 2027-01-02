// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp.Repositories;

/// <summary>
/// An online repository bound to one signed-in principal. Each operation uses
/// a freshly authorized lease and delegates repository rules to InterfaceDB.
/// Capable providers can pin one committed generation for a read. Mutations
/// retain their revision preconditions and coordinated durable publication.
/// The TLS connection can be reused across independent leases.
/// </summary>
public sealed partial class TcpRepository<TContract> : IEnvelopeMetadataRepository<TContract>, InterfaceDB.Repositories.Synchronization.IRepositoryChangeNotifications, InterfaceDB.Repositories.Synchronization.IRepositoryCachePartition, IAsyncDisposable
    where TContract : class, IStoredContract<TContract>
{
    internal static readonly bool ContractHasIndexes = SearchIndexMetadata.HasIndexes(typeof(TContract));
    private readonly TcpRepositoryOptions<TContract> _options;
    private readonly RepositoryChanges<TContract> _changes;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IBoundAccountTokenProvider? _tokens;
    private readonly IObjectSerializer<TContract> _serializer;
    private int _disposed;
    private string? _scopeIdentity;
    private AccountIdentity? _accountIdentity;

    private readonly ITcpRepositoryOperations<TContract> _operations;
    private readonly ITcpRepositorySessions _sessions;
    private readonly ITcpQueryTranslator<TContract> _translator;

    public TcpRepository(TcpRepositoryOptions<TContract> options)
        : this(options, SearchIndexServices.Default, TcpRepositoryFactory<TContract>.Default,
            TcpRepositoryFactory<TContract>.DefaultTranslator) { }

    internal TcpRepository(TcpRepositoryOptions<TContract> options, SearchIndexServices indexFactory,
        ITcpRepositoryFactory<TContract> factory, ITcpQueryTranslator<TContract> translator,
        IObjectChangeTrackerFactory<TContract>? changeTrackers = null)
    {
        _translator = translator;
        ArgumentNullException.ThrowIfNull(options);
        _changes = new(this, options.ChangeTrackers ?? changeTrackers ?? ObjectChangeTrackerFactory<TContract>.Default);
        options.Validate();
        var declaration = StorageAccessPolicy.Find<TContract>();
        _options = declaration is null ? options : options with
        {
            Connection = options.Connection with { RequiredStorageAccess = declaration.DeclarationId }
        };
        _serializer = options.ResolveSerializer();
        _tokens = options.Connection.AuthenticationMode == TcpStoreAuthenticationMode.Provider
            ? null : options.Connection.TokenProvider as IBoundAccountTokenProvider ?? new BoundTokenProvider(options.Connection.TokenProvider!);
        _accountIdentity = options.Connection.ExpectedAccountIdentity;
        _scopeIdentity = options.Connection.ExpectedScopeIdentity;
        _searchServices = indexFactory with
        {
            Embeddings = options.Embeddings ?? indexFactory.Embeddings,
            Resolver = options.EmbeddingResolver ?? indexFactory.Resolver,
            Vectors = options.VectorIndexes ?? indexFactory.Vectors,
            Ranker = options.Ranker ?? indexFactory.Ranker,
            Access = options.QueryAccessPolicy ?? indexFactory.Access,
            RecoveryPolicy = options.IndexRecoveryPolicy ?? indexFactory.RecoveryPolicy,
            Statistics = options.IndexStatistics ?? indexFactory.Statistics,
            Store = indexFactory.Store ?? options.Connection.StoreAlias
        };
        _operations = factory.CreateOperations(_options,
            _searchServices.Access is null ? _searchServices : _searchServices with { Access = null },
            _serializer, ReadFreshPhysicalAsync);
        _sessions = factory.CreateSessions();
    }

    public ContractRepositoryType RepositoryType => ContractRepositoryType.Remote;
    public string RunningVersion => _options.Contract.ActiveVersion!;

    private async ValueTask<ITcpRepositoryLease> ConnectAsync(CancellationToken cancellationToken, Access access = Access.Snapshot,
        ReadPlan? read = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.AdmissionTimeout);
        await EnsureScopeAsync(deadline.Token, openingLease: true).ConfigureAwait(false);
        var inline = _options.Connection.UseInlineReads && _options.RecordProjection is null && _options.ScopedKeys is null;
        var connection = _options.Connection with
        {
            TokenProvider = _tokens,
            NegotiateServerSearch = CanSendSearch(),
            // Only an explicitly read-only operation may share admission.
            // Composition and key migration can write even after a full scan.
            NegotiateCommittedRead = _options.RecordProjection is null
                && access is Access.RecordId or Access.KeyedRead or Access.Search or Access.UnindexedSnapshot or Access.Initialize,
            // Offer the extended lease protocol even if initialization opens the socket.
            // Requested() asks for cursors only for eligible keyed operations.
            NegotiateCommitCursors = _options.UseBatchCommitCursors
                && CanReusePlainKeyMetadata,
            NegotiateConcurrentUpdates = CanOfferConcurrentUpdates,
            PrepareUpdateKey = read?.UpdateKey,
            PrepareInlineRead = inline ? read?.Attach : null,
            NegotiateKeyedReads = access == Access.RecordId && _options.RecordProjection is null
                || (access is Access.Keyed or Access.KeyedRead) && _options.UseChangeTrackingForKeyedOperations,
            // A snapshot replaces the last grant on this socket too. Ask again for
            // the next point without changing the current write or delta protocol.
            NegotiateNextInlinePoint = inline && (access is Access.Snapshot or Access.Search or Access.Initialize
                || access == Access.UnindexedSnapshot && read is null),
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
                var store = await _sessions.OpenAsync(connection, deadline.Token).ConfigureAwait(false);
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
            if (!ScopedEncodedStore.IsCanonicalPartition(identity))
                throw new UnauthorizedAccessException("A declared repository requires a server-approved partition.");
            if (StorageAccessPolicy.Find<TContract>()?.Mode == InterfaceDB.Contracts.StorageAccessMode.User)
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

    private bool CanOfferConcurrentUpdates => _options.UseConcurrentUpdates && _options.Connection.UseConnectionLogin
        && _options.BatchMutationReads && CanReusePlainKeyMetadata;
    private bool CanReusePlainKeyMetadata => _options.CanReusePlainKeyMetadata(_serializer);

    internal enum Access { Snapshot, Initialize, Keyed, UnindexedSnapshot, RecordId, Search, KeyedRead }
    internal readonly record struct PreparedSource(IEncodedEnvelopeStore Store, string? SnapshotCursor = null,
        Expression<Func<TContract, bool>>? Search = null, RemoteEnvelopeRepository<TContract>.Snapshot? Matches = null,
        string? ExistingKey = null, WriteSequence? Writes = null, AuthorizedSearchPage<TContract>? Page = null);
    private delegate ValueTask<PreparedSource> PrepareSource(ITcpRepositoryLease session, CancellationToken token);
    private sealed record ReadPlan(PrepareSource Prepare,
        Func<TransportLimits, RepositoryFeatures, EncodedStoreRequest?>? Attach = null,
        Func<string?>? UpdateKey = null);

    private ValueTask<TResult> WithRepositoryAsync<TResult>(
        Func<IEnvelopeMetadataRepository<TContract>, ValueTask<TResult>> operation, CancellationToken cancellationToken,
        ReadPlan? prepare = null, Access access = Access.Snapshot)
        => !DatabaseTelemetryOperation.IsEnabled(_options.Connection.Telemetry ?? _options.StoragePolicy.Telemetry)
            ? WithRepositoryAsyncUnobserved(operation, cancellationToken, prepare, access)
            : WithRepositoryAsyncObserved(operation, cancellationToken, prepare, access);

    private ValueTask<TResult> WithRepositoryAsyncObserved<TResult>(
        Func<IEnvelopeMetadataRepository<TContract>, ValueTask<TResult>> operation, CancellationToken cancellationToken,
        ReadPlan? prepare, Access access)
        => TransportTelemetry.ObserveAsync(_options.Connection.Telemetry ?? _options.StoragePolicy.Telemetry, DatabaseComponent.TcpRepository, DatabaseOperation.Execute,
                () => WithRepositoryAsyncUnobserved(operation, cancellationToken, prepare, access), log: true, bytes: 0);

    private async ValueTask<TResult> WithRepositoryAsyncUnobserved<TResult>(
        Func<IEnvelopeMetadataRepository<TContract>, ValueTask<TResult>> operation, CancellationToken cancellationToken,
        ReadPlan? prepare, Access access)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (access is Access.RecordId or Access.KeyedRead) RequireRead();
        var admission = TcpPhaseTrace.Log.Start();
        if (!await _gate.WaitAsync(_options.AdmissionTimeout, cancellationToken).ConfigureAwait(false))
            throw new TimeoutException("Timed out waiting for another local repository operation.");
        try
        {
            if (admission != 0)
                TcpPhaseTrace.Log.RepositoryAdmission(System.Diagnostics.Stopwatch.GetElapsedTime(admission).Ticks);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await using var session = await ConnectAsync(cancellationToken, access, prepare).ConfigureAwait(false);
            var encryption = _options.ScopedKeys is null ? null
                : await BindEncryptionAsync(session.ScopeIdentity, cancellationToken).ConfigureAwait(false);
            var source = prepare is null ? new PreparedSource(session) : await prepare.Prepare(session, cancellationToken).ConfigureAwait(false);
            // A combined existence reply covers exactly one physical key. It must
            // neither refresh nor populate the repository-wide key directory.
            var mode = access != Access.KeyedRead ? access
                : source.Matches is null ? Access.Keyed : Access.RecordId;
            var result = await _operations.ExecuteAsync(source, session.Limits, session.SupportsKeyedReads, mode,
                encryption, operation, cancellationToken).ConfigureAwait(false);
            await session.CompleteAsync(cancellationToken).ConfigureAwait(false);
            return _changes.Result(result);
        }
        finally { _gate.Release(); }
    }

    private ValueTask<TContract?> ReadFreshPhysicalAsync(string key, CancellationToken token)
        => WithRepositoryAsync(async repository =>
        {
            await foreach (var entity in repository.QueryManyByStorageKeyAsync(key, token).ConfigureAwait(false))
                if (entity.Envelope?.EnvelopeCacheKey == key) return entity;
            return null;
        }, token, access: Access.KeyedRead);

    private async IAsyncEnumerable<T> StreamAsync<T>(
        Func<IEnvelopeMetadataRepository<TContract>, IAsyncEnumerable<T>> operation,
        [EnumeratorCancellation] CancellationToken cancellationToken, Access access = Access.Snapshot, ReadPlan? prepare = null,
        Expression<Func<T, bool>>? filter = null) where T : class, TContract
    {
        if (filter is not null)
        {
            Engine.Indexes.QueryAccess<TContract>.Filter(_searchServices, filter);
            RequireRead(typeof(T));
        }
        // Release the store before handing control to an arbitrary application/UI enumerator.
        var snapshot = await WithRepositoryAsync(async repository =>
        {
            var result = new List<T>();
            await foreach (var item in operation(repository).WithCancellation(cancellationToken).ConfigureAwait(false))
                result.Add(item);
            return result;
        }, cancellationToken, prepare, access).ConfigureAwait(false);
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
        try
        {
            try { _sessions.Dispose(); }
            finally { _operations.Dispose(); }
        }
        finally { _gate.Release(); }
    }

    private AccountIdentity CurrentAccount => _tokens?.Identity ?? Volatile.Read(ref _accountIdentity)
        ?? throw new UnauthorizedAccessException("A server-authenticated account is required.");
}
