// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Networking.Tcp.Accounts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Networking.Tcp;

/// <summary>
/// Embeddable TLS listener over host-owned stores. Committed read views are
/// independent of writer admission. Other operations coordinate per scope.
/// Stop the host before disposing borrowed stores and certificates.
/// </summary>
public sealed partial class TcpStoreHost : IAsyncDisposable
{
    private sealed record RegisteredStore(TcpStoreRegistration Registration, SemaphoreSlim SessionGate,
        ConcurrentDictionary<string, TaskCompletionSource?> ScopeSessions, IDataAccessPolicy Policy, byte[]? ContractDescriptorPayload)
    {
        internal SharedScopeScheduler? Scheduler { get; } = Registration.MaximumConcurrentUpdates > 1
            ? new SharedScopeScheduler(Registration.MaximumConcurrentUpdates) : null;
        // A caller-dependent endpoint must retain its own isolation contract.
        internal ICommittedReadSource? CommittedReads { get; } =
            Registration.RecordEndpoint is null && Registration.Store is not IAccessContextEncodedStore
                ? Registration.Store as ICommittedReadSource : null;
        internal ITcpQueryExecutor? Search { get; } = Registration.Search?.Create(Registration, Policy);
        internal EncodedStoreCapabilities Capabilities => Registration.Store.Capabilities
            | ((Registration.Store.Capabilities & (EncodedStoreCapabilities.AtomicBatch | EncodedStoreCapabilities.Write))
                == (EncodedStoreCapabilities.AtomicBatch | EncodedStoreCapabilities.Write)
                ? EncodedStoreCapabilities.ReserveRevisions : EncodedStoreCapabilities.None);
    }
    private sealed class Connection(TcpClient client)
    {
        internal TcpClient Client { get; } = client;
        internal Task Completion { get; set; } = Task.CompletedTask;
    }

    private readonly TcpStoreHostOptions _options;
    private readonly IAuthenticationProvider? _authentication;
    private readonly Dictionary<string, RegisteredStore> _stores;
    private readonly TcpListener _listener;
    private readonly byte[]? _recordSecret;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _connectionSlots;
    private readonly SemaphoreSlim _subscriptionSlots;
    private readonly SemaphoreSlim _idleSlots;
    private readonly bool _offerReuse;
    private readonly bool _offerLeases;
    private readonly ConcurrentDictionary<long, Connection> _connections = new();
    private readonly Task _acceptLoop;
    private readonly object _disposeLock = new();
    private Task? _disposeTask;
    private long _nextConnectionId;

    private TcpStoreHost(TcpStoreHostOptions options)
    {
        _options = options;
        _authentication = options.AuthenticationProvider ?? (options.TokenValidator is null ? null : new JwtAuthenticationProvider(options.TokenValidator, options.TimeProvider));
        _stores = new(StringComparer.Ordinal);
        foreach (var registration in options.Stores)
        {
            ArgumentNullException.ThrowIfNull(registration);
            TransportValidation.Alias(registration.Alias);
            ArgumentNullException.ThrowIfNull(registration.Manifest);
            ArgumentNullException.ThrowIfNull(registration.Store);
            registration.Manifest.Validate();
            var commitMode = TransportValidation.CommitCapability(registration.Store.Capabilities);
            if (registration.Store is Engine.Storage.IStorageCommitDiagnostics { CommitInfo: { } commit }
                && commit.ConfirmsDurability != (commitMode == EncodedStoreCapabilities.DurableCommits))
                throw new ArgumentException("The registered store's commit guarantee contradicts its capabilities.");
            StorageAccessPolicy.ValidateBinding(registration.DeclaredAccess, registration.AccessPolicy);
            var policy = registration.AccessPolicy ?? options.DefaultAccessPolicy ?? UnrestrictedDataAccessPolicy.Instance;
            if (registration.MaximumConcurrentUpdates is < 1 or > 16)
                throw new ArgumentOutOfRangeException(nameof(registration.MaximumConcurrentUpdates));
            if (registration.MaximumConcurrentUpdates > 1 && (!options.AllowConnectionLogin
                || registration.Store is not IExactBatchJournal { SupportsCommitCursors: true }
                || registration.Store is IAccessContextEncodedStore || registration.RecordEndpoint is not null
                || policy is not IUnrestrictedDataAccessPolicy))
                throw new ArgumentException("Concurrent updates require connection login and a shared, exact, opaque journal.");
            if (TcpRecordProtocol.IsRecordFormat(registration.Manifest.EnvelopeFormat) != (registration.RecordEndpoint is not null))
                throw new ArgumentException("The record transport format requires a matching server-side record contract.");
            registration.RecordEndpoint?.Validate(registration, policy, options);
            if (policy is IDeclaredStorageAccess && _authentication is null)
                throw new ArgumentException("An attributed store requires an authenticated security identity.");
            if (_authentication?.RequiresDataIsolation == true && policy is IUnrestrictedDataAccessPolicy)
                throw new ArgumentException("Multi-account authentication requires an explicit partitioning data access policy for every store.");
            if (_stores.Values.Any(existing => ReferenceEquals(existing.Registration.Store, registration.Store)))
                throw new ArgumentException("A physical store can be registered under only one alias.");
            var descriptor = registration.ContractDescriptorProvider?.GetDescriptor(registration.Alias, registration.Manifest);
            var descriptorPayload = descriptor is null ? null : ContractDescriptorWire.Encode(descriptor, registration.Manifest);
            _stores.Add(registration.Alias, new(registration, new(1, 1), new(StringComparer.Ordinal), policy, descriptorPayload));
        }
        if (_stores.Count == 0) throw new ArgumentException("At least one configured store is required.");
        _connectionSlots = new(options.MaximumConnections, options.MaximumConnections);
        var subscriptions = options.MaximumSubscriptions ?? options.MaximumConnections / 2;
        _subscriptionSlots = new(subscriptions, Math.Max(1, subscriptions));
        var idle = options.MaximumIdleConnections ?? options.MaximumConnections - subscriptions - 1;
        _idleSlots = new(idle, Math.Max(1, idle));
        _offerReuse = idle > 0 && options.AuthenticationMode is TcpStoreAuthenticationMode.JwtBearer or TcpStoreAuthenticationMode.Provider;
        _offerLeases = _offerReuse || (options.AuthenticationMode is TcpStoreAuthenticationMode.JwtBearer or TcpStoreAuthenticationMode.Provider
            && _stores.Values.Any(store => store.Search is not null || store.CommittedReads is not null));
        _listener = new(options.ListenEndPoint);
        if (_stores.Values.Any(s => s.Registration.RecordEndpoint is not null))
        {
            if (options.RecordIdentitySigningKey is { } provider)
            {
                var key = provider.GetCurrentKey();
                if (key.Length != TcpRecordProofs.Size)
                    throw new ArgumentException("A dedicated 32-byte record identity signing key is required.");
                _recordSecret = key.ToArray();
            }
            else _recordSecret = RandomNumberGenerator.GetBytes(TcpRecordProofs.Size);
        }
        try
        {
            _listener.Start(options.MaximumConnections);
            LocalEndPoint = (IPEndPoint)_listener.LocalEndpoint;
            _acceptLoop = AcceptLoopAsync();
        }
        catch
        {
            if (_recordSecret is not null) CryptographicOperations.ZeroMemory(_recordSecret);
            _listener.Stop();
            throw;
        }
    }

    public IPEndPoint LocalEndPoint { get; }
    public Task Completion => _acceptLoop;

    public static async ValueTask<TcpStoreHost> StartAsync(TcpStoreHostOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.ListenEndPoint);
        ArgumentNullException.ThrowIfNull(options.ServerCertificate);
        ArgumentNullException.ThrowIfNull(options.Stores);
        if (!Enum.IsDefined(options.AuthenticationMode)) throw new ArgumentOutOfRangeException(nameof(options.AuthenticationMode));
        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        if (TransportValidation.RequiresCertificate(options.AuthenticationMode)) ArgumentNullException.ThrowIfNull(options.AuthorizeClient);
        if (TransportValidation.RequiresToken(options.AuthenticationMode))
        {
            ArgumentNullException.ThrowIfNull(options.TokenValidator);
            ArgumentNullException.ThrowIfNull(options.AuthorizeIdentity);
        }
        else if (options.AuthenticationMode == TcpStoreAuthenticationMode.Provider)
        {
            ArgumentNullException.ThrowIfNull(options.AuthenticationProvider);
            ArgumentNullException.ThrowIfNull(options.AuthorizeIdentity);
            if (options.TokenValidator is not null) throw new ArgumentException("Provider mode cannot also configure TokenValidator.");
        }
        else if (options.TokenValidator is not null || options.AuthorizeIdentity is not null)
            throw new ArgumentException("Token validation and identity authorization require a JWT authentication mode.");
        if (options.AuthenticationMode != TcpStoreAuthenticationMode.Provider && (options.AuthenticationProvider is not null || options.AccountManager is not null))
            throw new ArgumentException("An authentication provider or account manager requires Provider mode.");
        if (options.AllowConnectionLogin && (options.AuthenticationMode != TcpStoreAuthenticationMode.Provider
            || options.AuthenticationProvider is not IConnectionLoginProvider))
            throw new ArgumentException("Connection login requires a compatible authentication provider.");
        ValidateAdmissionWait(options, options.MaximumInlineReadWait, nameof(options.MaximumInlineReadWait));
        ValidateAdmissionWait(options, options.MaximumRepositoryLeaseWait, nameof(options.MaximumRepositoryLeaseWait));
        ArgumentNullException.ThrowIfNull(options.Limits);
        if (!options.ServerCertificate.HasPrivateKey) throw new ArgumentException("The server certificate requires a private key.");
        if (options.MaximumConnections is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(options.MaximumConnections));
        if (options.MaximumSubscriptions is { } subscriptions && (subscriptions < 0 || subscriptions >= options.MaximumConnections))
            throw new ArgumentOutOfRangeException(nameof(options.MaximumSubscriptions), "Reserve at least one connection for storage operations.");
        if (options.MaximumIdleConnections is { } idle && (idle < 0 ||
            idle >= options.MaximumConnections - (options.MaximumSubscriptions ?? options.MaximumConnections / 2)))
            throw new ArgumentOutOfRangeException(nameof(options.MaximumIdleConnections), "Reserve the subscription budget and at least one new operation.");
        options.Limits.Validate();
        TransportValidation.Duration(options.HandshakeTimeout, nameof(options.HandshakeTimeout));
        TransportValidation.Duration(options.IdleTimeout, nameof(options.IdleTimeout));
        TransportValidation.Duration(options.MaximumSessionLifetime, nameof(options.MaximumSessionLifetime));
        TransportValidation.Duration(options.MaximumOperationTimeout, nameof(options.MaximumOperationTimeout));
        if (options.AuthenticationProvider is not null) await options.AuthenticationProvider.ValidateConfigurationAsync(cancellationToken).ConfigureAwait(false);
        return new TcpStoreHost(options);
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                await _connectionSlots.WaitAsync(_shutdown.Token).ConfigureAwait(false);
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_shutdown.Token).ConfigureAwait(false); }
                catch { _connectionSlots.Release(); throw; }
                client.NoDelay = true;
                var id = Interlocked.Increment(ref _nextConnectionId);
                var connection = new Connection(client);
                _connections[id] = connection;
                connection.Completion = RunConnectionAsync(id, client);
            }
        }
        catch (Exception ex) when (_shutdown.IsCancellationRequested && ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        catch (Exception ex)
        {
            Report(ex);
            _shutdown.Cancel();
            foreach (var connection in _connections.Values) connection.Client.Dispose();
            throw;
        }
    }

    private async Task RunConnectionAsync(long id, TcpClient client)
    {
        DatabaseTelemetryScope.Gauge(_options.Telemetry, DatabaseGauge.Connections, 1);
        var diagnosticId = DatabaseTelemetryOperation.IsEnabled(_options.Telemetry) ? Guid.NewGuid() : Guid.Empty;
        DatabaseTelemetryScope Admission() => DatabaseTelemetryScope.Start(_options.Telemetry,
            DatabaseComponent.TcpHost, DatabaseOperation.Connect, log: true).WithConnection(diagnosticId);
        var telemetry = Admission();
        var handshaking = true;
        var requiresCertificate = TransportValidation.RequiresCertificate(_options.AuthenticationMode);
        try
        {
            using (client)
            using (var stream = new SslStream(client.GetStream(), false, requiresCertificate ? _options.ClientCertificateValidation : null))
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                handshake.CancelAfter(_options.HandshakeTimeout);
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _options.ServerCertificate,
                    ApplicationProtocols = RepositoryLeaseProtocol.Offer(_offerLeases),
                    ClientCertificateRequired = requiresCertificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.Online
                }, handshake.Token).ConfigureAwait(false);
                if (requiresCertificate && (!stream.IsMutuallyAuthenticated || stream.RemoteCertificate is null))
                    throw new AuthenticationException("A client certificate is required.");
                var negotiated = _offerLeases && RepositoryLeaseProtocol.Negotiated(stream);
                var hello = await ReadHelloAsync(stream, handshake.Token).ConfigureAwait(false);
                if (hello is null) return;
                var current = telemetry;
                telemetry = default;
                handshaking = false;
                var released = await ServeHelloAsync(id, client, stream, hello, requiresCertificate,
                    negotiated, null, current, handshake.Token).ConfigureAwait(false);
                hello = null;
                using var points = negotiated ? new PointReplies(this) : null;
                while (released is not null)
                {
                    // No exclusive lease, authenticated principal or raw credential while idle.
                    hello = await AwaitNextLeaseAsync(stream, released, points).ConfigureAwait(false);
                    if (hello is null || _options.TimeProvider.GetUtcNow() >= released.ExpiresAt) return;
                    using var renewal = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                    renewal.CancelAfter(_options.HandshakeTimeout);
                    released = await ServeHelloAsync(id, client, stream, hello, requiresCertificate,
                        negotiated, released, Admission(), renewal.Token, points).ConfigureAwait(false);
                    hello = null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException or SocketException or ObjectDisposedException)
        {
            TransportTelemetry.Fail(telemetry, ex);
            if (!_shutdown.IsCancellationRequested && ex is not OperationCanceledException) Report(ex, record: !handshaking);
        }
        catch (Exception ex) { TransportTelemetry.Fail(telemetry, ex); Report(ex, record: !handshaking); }
        finally
        {
            DatabaseTelemetryScope.Gauge(_options.Telemetry, DatabaseGauge.Connections, -1);
            DatabaseTelemetryScope.Start(_options.Telemetry, DatabaseComponent.TcpHost, DatabaseOperation.Disconnect, log: true).WithConnection(diagnosticId).Complete();
            client.Dispose();
            _connections.TryRemove(id, out _);
            _connectionSlots.Release();
        }
    }

    private ValueTask<WireMessage?> ReadHelloAsync(SslStream stream, CancellationToken token)
        => TransportFrameCodec.ReadAsync(stream, _options.Limits,
            Math.Min(TransportValidation.MaximumHelloFrameBytes, _options.Limits.MaximumFrameBytes), token);

    private async ValueTask<ReleasedLease?> ServeHelloAsync(long id, TcpClient client, SslStream stream,
        WireMessage hello, bool requiresCertificate, bool negotiated, ReleasedLease? last,
        DatabaseTelemetryScope connectionTelemetry, CancellationToken token, PointReplies? delivery = null)
    {
        var previous = last?.Binding;
        RegisteredStore? lease = null;
        RegisteredStore? selected = null;
        string? scopeLease = null;
        SharedScopeScheduler.Lease? scheduled = null;
        IEncodedEnvelopeStore? committed = null;
        var subscriptionReserved = false;
        void ReleaseStore()
        {
            if (lease is null || committed is not null) return;
            if (scheduled is not null) scheduled.Dispose();
            else if (scopeLease is null) lease.SessionGate.Release();
            else if (lease.ScopeSessions.TryRemove(scopeLease, out var released)) released?.TrySetResult();
            lease = null;
        }
        try
        {
            var sourceAddress = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            if (previous is null && hello.Kind == WireMessageKind.CreateAccount)
            {
                await ServeAccountCreationAsync(stream, hello, sourceAddress, token).ConfigureAwait(false);
                return null;
            }
            var attached = negotiated ? AttachedRead(last, hello) : null;
            if (attached is not null) hello = hello with { Request = null, TimeoutMilliseconds = 0 };
            var rejection = ValidateHello(hello);
            if (hello.Features != RepositoryFeatures.None && !negotiated)
                rejection = RemoteErrorCode.ProtocolError;
            if (Requested(hello, RepositoryFeatures.ConcurrentUpdate)
                && (last is not { Binding.Kind: WireMessageKind.Hello, Login: not null }
                    || (hello.Capabilities & UpdateRound.RequiredOperations) != UpdateRound.RequiredOperations))
                rejection = RemoteErrorCode.ProtocolError;
            if (previous is not null && !previous.Accepts(hello)) rejection = RemoteErrorCode.Unauthorized;
            var login = last?.Login;
            var discoveryLogin = previous is null && hello.Kind == WireMessageKind.Discover
                && _options.AllowConnectionLogin && _offerReuse && Requested(hello, RepositoryFeatures.ConnectionLogin);
            var connectionLogin = discoveryLogin || _options.AllowConnectionLogin && _offerReuse
                && Requested(hello, RepositoryFeatures.ConnectionLogin);
            if (last is not null && (connectionLogin != (login is not null) || login is not null && hello.AccessToken is not null))
                rejection = RemoteErrorCode.Unauthorized;
            AuthenticatedIdentity? identity = null;
            DataAccessScope? accessScope = null;
            AccountIdentity? actor = null;
            if (rejection == RemoteErrorCode.None && hello.AuthenticationMode != _options.AuthenticationMode)
                rejection = RemoteErrorCode.AuthenticationRequired;
            if (rejection == RemoteErrorCode.None && _authentication is not null)
            {
                if (login is null && string.IsNullOrWhiteSpace(hello.AccessToken)) rejection = RemoteErrorCode.AuthenticationRequired;
                else
                {
                    try
                    {
                        if (login is not null)
                        {
                            identity = await login.RevalidateAsync(token).ConfigureAwait(false);
                        }
                        else if (connectionLogin)
                        {
                            (identity, login) = await ((IConnectionLoginProvider)_authentication).AuthenticateConnectionAsync(
                                ProviderAuthenticationWire.Decode(hello.AccessToken!), sourceAddress, token).ConfigureAwait(false);
                            if (login is null) throw new UnauthorizedAccessException();
                        }
                        else
                        {
                            var credentials = _options.AuthenticationMode == TcpStoreAuthenticationMode.Provider
                                ? ProviderAuthenticationWire.Decode(hello.AccessToken!) : new AuthenticationCredentials("jwt", hello.AccessToken!);
                            identity = await AuthenticateClientAsync(credentials, sourceAddress, token).ConfigureAwait(false);
                        }
                        if (_options.AuthenticationMode == TcpStoreAuthenticationMode.Provider && identity is not null)
                            actor = identity.GetAccountIdentity(); // Validate the receipt before admitting any store.
                        else if ((negotiated || hello.Kind == WireMessageKind.RecordHello) && identity?.SecurityIdentity is { } account)
                            actor = new(account.Authority, account.UserId);
                        if (identity?.Principal.Identity?.IsAuthenticated != true
                            || identity.ExpiresAt <= _options.TimeProvider.GetUtcNow()) rejection = RemoteErrorCode.Unauthorized;
                        else if (!await SessionValidAsync(identity, token).ConfigureAwait(false)
                            || !_options.AuthorizeIdentity!(identity, hello.StoreAlias!, hello.Capabilities))
                            rejection = RemoteErrorCode.Unauthorized;
                    }
                    catch (AuthenticationBusyException) { rejection = RemoteErrorCode.Busy; }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception)
                    {
                        // Validation libraries/custom validators can include credentials in exception details.
                        Report(new AuthenticationException("Authentication or authorization failed."));
                        rejection = RemoteErrorCode.Unauthorized;
                    }
                }
            }
            else if (rejection == RemoteErrorCode.None && hello.AccessToken is not null)
                rejection = RemoteErrorCode.Unauthorized;
            if (rejection == RemoteErrorCode.None && requiresCertificate)
            {
                using var certificate = new X509Certificate2(stream.RemoteCertificate!);
                if (!_options.AuthorizeClient!(certificate, hello.StoreAlias!)) rejection = RemoteErrorCode.Unauthorized;
            }
            if (rejection == RemoteErrorCode.None)
            {
                if (!_stores.TryGetValue(hello.StoreAlias!, out var candidate)) rejection = RemoteErrorCode.UnknownStore;
                else if (candidate.Registration.RecordEndpoint is not null && hello.Kind == WireMessageKind.RecordHello
                    && (actor is null || actor.Authority.Length > 1024 || actor.Subject.Length > 1024))
                    rejection = RemoteErrorCode.Unauthorized;
                else if (hello.StorageAccessId is { } required && required != (candidate.Policy as IDeclaredStorageAccess)?.DeclarationId)
                    rejection = RemoteErrorCode.Unauthorized;
                else if ((accessScope = ResolveScope(candidate, new(identity, hello.StoreAlias!, hello.RequestedScope, hello.Capabilities))) is null
                    || (hello.ScopeIdentity is not null && hello.ScopeIdentity != accessScope.Identity)
                    || (previous is not null && previous.Scope != accessScope.Identity)) rejection = RemoteErrorCode.Unauthorized;
                // Only distinguish a switched account after valid credentials and an approved
                // scope. Two family members may legitimately have identical permissions.
                else if (previous is not null && previous.Actor != actor) rejection = RemoteErrorCode.AccountChanged;
                else if (accessScope.Partition.Length != 0 && _options.Limits.MaximumKeyBytes <= ScopedEncodedStore.PrefixBytes) rejection = RemoteErrorCode.LimitExceeded;
                else if ((candidate.Capabilities & hello.Capabilities) != hello.Capabilities)
                    rejection = RemoteErrorCode.UnsupportedCapability;
                else if (hello.Kind is WireMessageKind.Discover or WireMessageKind.DescribeContract)
                {
                    if (hello.Manifest!.ContractIdentity != candidate.Registration.Manifest.ContractIdentity
                        || hello.Capabilities != (EncodedStoreCapabilities.Read | TransportValidation.CommitCapability(hello.Capabilities)))
                        rejection = RemoteErrorCode.IncompatibleManifest;
                    else if (hello.Kind == WireMessageKind.DescribeContract && candidate.ContractDescriptorPayload is null)
                        rejection = RemoteErrorCode.UnsupportedCapability;
                    else selected = candidate;
                }
                else if (candidate.Registration.Manifest != hello.Manifest) rejection = RemoteErrorCode.IncompatibleManifest;
                else if (hello.Kind != WireMessageKind.Subscribe
                    && (hello.Kind == WireMessageKind.RecordHello) != (candidate.Registration.RecordEndpoint is not null))
                    rejection = RemoteErrorCode.IncompatibleManifest;
                else if (hello.Kind == WireMessageKind.Subscribe
                    && (hello.Capabilities & (EncodedStoreCapabilities.Read | EncodedStoreCapabilities.Enumerate))
                        != (EncodedStoreCapabilities.Read | EncodedStoreCapabilities.Enumerate))
                    rejection = RemoteErrorCode.UnsupportedCapability;
                else if (hello.Kind == WireMessageKind.Subscribe)
                {
                    if (!_subscriptionSlots.Wait(0)) rejection = RemoteErrorCode.Busy;
                    else { selected = candidate; subscriptionReserved = true; }
                }
                else
                {
                    long admittedAt = attached is not null && _options.MaximumInlineReadWait > TimeSpan.Zero
                        ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                    var renewed = last is { Binding: not null, Login: not null }
                        && hello.Kind == WireMessageKind.Hello && hello.Request is null;
                    // An authenticated read may pin a committed view. No slot
                    // in the writer scheduler or scope session is then owned.
                    // A failed capture is never retried against a different view.
                    var admissionStart = TcpPhaseTrace.Log.Start();
                    if (identity is not null && Requested(hello, RepositoryFeatures.CommittedRead))
                        committed = candidate.CommittedReads?.TryOpenCommittedRead();
                    ScopeAdmission admission;
                    if (committed is not null)
                        admission = ScopeAdmission.Granted;
                    else if (candidate.Scheduler is { } scheduler)
                    {
                        (admission, scheduled) = await AcquireScheduledAsync(scheduler, attached, renewed, hello.UpdateKey,
                            Requested(hello, RepositoryFeatures.CommittedRead), token)
                            .ConfigureAwait(false);
                    }
                    else
                        admission = await AcquireScopeAsync(candidate, accessScope.Partition, attached, renewed, token).ConfigureAwait(false);
                    if (admissionStart != 0)
                        TcpPhaseTrace.Log.HostAdmission(committed is not null ? 1 : candidate.Scheduler is not null ? 2 : 3,
                            (long)admission, System.Diagnostics.Stopwatch.GetElapsedTime(admissionStart).Ticks);
                    if (admission == ScopeAdmission.Busy) rejection = RemoteErrorCode.Busy;
                    else
                    {
                        selected = lease = candidate;
                        if (accessScope.Partition.Length != 0) scopeLease = accessScope.Partition;
                        if (admission == ScopeAdmission.Waited)
                        {
                            // A login or policy may have changed while another operation owned the scope.
                            identity = await RevalidateWaiterAsync(login!, actor!, candidate, accessScope, hello, token)
                                .ConfigureAwait(false);
                            if (identity is null) rejection = RemoteErrorCode.Unauthorized;
                            else if (attached is not null)
                            {
                                // Waiting never buys an extra operation timeout.
                                var remaining = Math.Min(attached.TimeoutMilliseconds, _options.MaximumOperationTimeout.TotalMilliseconds)
                                    - System.Diagnostics.Stopwatch.GetElapsedTime(admittedAt).TotalMilliseconds;
                                if (remaining < 1) rejection = RemoteErrorCode.DeadlineExceeded;
                                else attached = attached with { TimeoutMilliseconds = (int)remaining };
                            }
                        }
                    }
                }
            }
            if (rejection == RemoteErrorCode.None && identity is not null && identity.ExpiresAt <= _options.TimeProvider.GetUtcNow())
                rejection = RemoteErrorCode.AuthenticationExpired;
            if (rejection == RemoteErrorCode.None && last is not null && last.ExpiresAt <= _options.TimeProvider.GetUtcNow())
                rejection = RemoteErrorCode.DeadlineExceeded;
            if (rejection != RemoteErrorCode.None)
            {
                connectionTelemetry.CompleteWithReason(TransportTelemetry.Reason(rejection), DatabaseOutcome.Failure,
                    TransportTelemetry.Error(rejection), recoverable: rejection == RemoteErrorCode.Busy);
                connectionTelemetry = default;
                await TransportFrameCodec.WriteAsync(stream, new()
                {
                    Kind = WireMessageKind.HelloResult, CorrelationId = hello.CorrelationId, Error = rejection
                }, _options.Limits, token).ConfigureAwait(false);
                return null;
            }
            var hostLimits = _options.Limits;
            if (attached is null)
            {
                connectionTelemetry.Complete();
                connectionTelemetry = default;
            }
            if (accessScope!.Partition.Length != 0)
                hostLimits = hostLimits with { MaximumKeyBytes = hostLimits.MaximumKeyBytes - ScopedEncodedStore.PrefixBytes };
            var limits = hostLimits.Intersect(hello.Limits!);
            if (hello.Kind is WireMessageKind.Discover or WireMessageKind.DescribeContract)
            {
                var reply = new WireMessage
                {
                    Kind = WireMessageKind.HelloResult, CorrelationId = 1,
                    Features = discoveryLogin ? RepositoryFeatures.ConnectionLogin : RepositoryFeatures.None,
                    Manifest = selected!.Registration.Manifest, Limits = limits, Capabilities = hello.Capabilities,
                    StorageAccessId = hello.StorageAccessId,
                    AuthenticationMode = _options.AuthenticationMode, ScopeIdentity = accessScope!.Identity,
                    AccessToken = ProviderAuthenticationWire.Receipt(_options.AuthenticationMode, identity)
                };
                if (hello.Kind == WireMessageKind.DescribeContract)
                {
                    reply = reply with { Response = new() { Found = true, Payload = selected.ContractDescriptorPayload } };
                    await WriteContractDescriptionAsync(stream, reply, limits, token).ConfigureAwait(false);
                }
                else await TransportFrameCodec.WriteAsync(stream, reply, limits, token).ConfigureAwait(false);
                if (discoveryLogin)
                {
                    var bound = new LeaseBinding(hello.Kind, hello.StoreAlias!, hello.Capabilities,
                        hello.RequestedScope, hello.StorageAccessId, accessScope.Identity, actor!);
                    var expiry = _options.TimeProvider.GetUtcNow() + _options.MaximumSessionLifetime;
                    if (identity!.ExpiresAt < expiry) expiry = identity.ExpiresAt;
                    return new(2, bound, expiry, login, limits, RepositoryFeatures.ConnectionLogin);
                }
                return null;
            }
            if (hello.Kind == WireMessageKind.Subscribe)
            {
                TransportValidation.ConfigureSubscriptionKeepAlive(client.Client);
                await ServeSubscriptionAsync(id, stream, limits, hello, selected!, identity, accessScope!, token).ConfigureAwait(false);
                return null;
            }
            var search = Requested(hello, RepositoryFeatures.Search)
                && (hello.Capabilities & TcpSearchProtocol.Required) == TcpSearchProtocol.Required
                ? lease!.Search : null;
            var keyed = Requested(hello, RepositoryFeatures.KeyedReads)
                && AllowKeyedReads(lease!, new(identity, hello.StoreAlias!, hello.RequestedScope, hello.Capabilities), accessScope);
            var features = login is null ? RepositoryFeatures.None : RepositoryFeatures.ConnectionLogin;
            if (keyed) features |= RepositoryFeatures.KeyedReads;
            bool readOnly = committed is not null || scheduled?.SharedSearch == true;
            if (readOnly) features |= RepositoryFeatures.CommittedRead;
            if (scheduled?.Update is not null)
            {
                if (!keyed || login is null || last!.Limits != limits)
                {
                    await TransportFrameCodec.WriteAsync(stream, new()
                    {
                        Kind = WireMessageKind.HelloResult, CorrelationId = hello.CorrelationId, Error = RemoteErrorCode.Unauthorized
                    }, limits, token).ConfigureAwait(false);
                    return null;
                }
                features |= RepositoryFeatures.ConcurrentUpdate;
            }
            var commitCursors = keyed && Requested(hello, RepositoryFeatures.CommitCursors)
                && (hello.Capabilities & BatchCommitReceipt.Required) == BatchCommitReceipt.Required
                && limits.MaximumPayloadBytes >= BatchCommitReceipt.MaximumBytes && limits.MaximumKeyBytes >= 64
                && lease!.Registration.RecordEndpoint is null
                && lease.Registration.Store is IExactBatchJournal { SupportsCommitCursors: true };
            if (commitCursors) features |= RepositoryFeatures.CommitCursors;
            if (search is not null) features |= RepositoryFeatures.Search;
            // The earlier agreement only allows attaching a read. A new admission must
            // independently authorize the same shape under the same resource limits.
            if (attached is not null)
            {
                if (limits != last!.Limits || !RepositoryLeaseProtocol.CanAttach(attached.Request!, features))
                {
                    var error = limits != last.Limits ? RemoteErrorCode.IncompatibleManifest : RemoteErrorCode.Unauthorized;
                    connectionTelemetry.CompleteWithReason(TransportTelemetry.Reason(error), DatabaseOutcome.Failure, TransportTelemetry.Error(error));
                    connectionTelemetry = default;
                    await TransportFrameCodec.WriteAsync(stream, new()
                    {
                        Kind = WireMessageKind.HelloResult, CorrelationId = hello.CorrelationId, Error = error
                    }, limits, token).ConfigureAwait(false);
                    return null;
                }
            }
            var admissionReply = new WireMessage
            {
                Kind = WireMessageKind.HelloResult, CorrelationId = hello.CorrelationId,
                Features = features,
                Manifest = lease!.Registration.Manifest, Limits = limits, Capabilities = hello.Capabilities,
                StorageAccessId = hello.StorageAccessId,
                AuthenticationMode = _options.AuthenticationMode, ScopeIdentity = accessScope!.Identity,
                AccessToken = ProviderAuthenticationWire.Receipt(_options.AuthenticationMode, identity)
            };
            var expiresAt = last?.ExpiresAt ?? _options.TimeProvider.GetUtcNow() + _options.MaximumSessionLifetime;
            if (login is not null && identity!.ExpiresAt < expiresAt) expiresAt = identity.ExpiresAt;
            var point = attached?.Request?.Command == EncodedStoreCommand.GetMany && last?.Binding is not null
                && login is not null ? delivery : null;
            if (point is null)
            {
                await TransportFrameCodec.WriteAsync(stream, admissionReply, limits, token).ConfigureAwait(false);
                connectionTelemetry.Complete();
            }
            else point.Begin(admissionReply, limits, expiresAt, connectionTelemetry, token);
            connectionTelemetry = default;
            IEncodedEnvelopeStore endpoint = committed ?? (lease.Registration.Store is IAccessContextEncodedStore contextual
                ? new AccessContextEncodedStore(contextual, new(identity, hello.StoreAlias!, hello.RequestedScope, hello.Capabilities))
                : lease.Registration.Store);
            using var traversal = new PartitionKeyTraversal(limits);
            var deadline = expiresAt;
            if (scheduled?.Update is not null)
            {
                // Bound a stalled participant without extending the physical login lifetime.
                var preparationLimit = _options.TimeProvider.GetUtcNow() + _options.MaximumOperationTimeout;
                if (preparationLimit < deadline) deadline = preparationLimit;
            }
            async ValueTask<bool> AuthorizeUpdate(CancellationToken ct)
            {
                var context = new DataAccessContext(identity, hello.StoreAlias!, hello.RequestedScope,
                    EncodedStoreCapabilities.AtomicBatch | EncodedStoreCapabilities.Write);
                return await RecordAccessValidAsync(lease!, context, accessScope, ct).ConfigureAwait(false)
                    && !ct.IsCancellationRequested && _options.TimeProvider.GetUtcNow() < deadline;
            }
            var update = scheduled?.Update is { } participant
                ? new UpdateSession(participant, new(_options.Telemetry, _shutdown.Token, _options.MaximumOperationTimeout,
                    _options.TimeProvider, deadline, AuthorizeUpdate)) : null;
            var sessionStore = new RepositoryRevisionStore(new ScopedEncodedStore(endpoint, accessScope!, traversal),
                _options.TimeProvider, limits, update);
            var releaseId = await ServeSessionAsync(stream, sessionStore, lease, limits, hello.Capabilities,
                hello.StoreAlias!, identity, actor, accessScope!, hello.RequestedScope, deadline, negotiated, search, keyed, commitCursors,
                attached, attached is not null || scheduled?.Update is not null ? ReleaseStore : null, scheduled,
                readOnly, point).ConfigureAwait(false);
            if (releaseId == 0) return null;
            // A custom validator without a stable identity remains a one-lease client.
            var binding = previous is { Kind: not WireMessageKind.Discover } ? previous
                : actor is null ? null : new LeaseBinding(hello.Kind, hello.StoreAlias!,
                    hello.Capabilities, hello.RequestedScope, hello.StorageAccessId, accessScope.Identity, actor);
            return new(releaseId, binding, expiresAt, login, limits, features);
        }
        catch (Exception ex)
        {
            TransportTelemetry.Fail(connectionTelemetry, ex);
            throw;
        }
        finally
        {
            ReleaseStore();
            if (committed is not null) await committed.DisposeAsync().ConfigureAwait(false);
            if (subscriptionReserved) _subscriptionSlots.Release();
        }
    }

    private DataAccessScope? ResolveScope(RegisteredStore store, DataAccessContext context)
    {
        try
        {
            var scope = store.Policy.Authorize(context);
            return _authentication?.RequiresDataIsolation == true && scope?.Partition.Length == 0 ? null : scope;
        }
        catch { return null; } // Policy failures are denials; never fall back to an unrestricted store.
    }

    private async ValueTask<bool> SessionValidAsync(AuthenticatedIdentity identity, CancellationToken token)
    {
        try { return _authentication is not null && await _authentication.IsSessionValidAsync(identity, token).ConfigureAwait(false); }
        catch { return false; } // Credential-store faults and custom provider exceptions fail closed.
    }

    private async ValueTask<bool> RecordAccessValidAsync(RegisteredStore registered, DataAccessContext context, DataAccessScope scope, CancellationToken token)
    {
        // An application callback cannot classify a completed write as a pre-commit rejection.
        try
        {
            return context.Identity is { } identity && ResolveScope(registered, context) == scope
                && await SessionValidAsync(identity, token).ConfigureAwait(false)
                && _options.AuthorizeIdentity!(identity, context.StoreAlias, context.RequiredCapabilities);
        }
        catch { return false; }
    }

    private bool SearchReadsAllowed(RegisteredStore registered, DataAccessContext context, DataAccessScope scope)
    {
        // A policy may distinguish individual commands from a combined capability
        // mask. Do not permit a search to obtain data those commands would deny.
        var extra = registered.Registration.RecordEndpoint is null ? EncodedStoreCapabilities.None : EncodedStoreCapabilities.Read;
        return AllowsRead(registered, context, scope, EncodedStoreCapabilities.Read)
            && AllowsRead(registered, context, scope, EncodedStoreCapabilities.Enumerate | extra)
            && AllowsRead(registered, context, scope, EncodedStoreCapabilities.GetMany | extra);
    }

    private static async ValueTask WriteContractDescriptionAsync(SslStream stream, WireMessage reply,
        TransportLimits limits, CancellationToken cancellationToken)
    {
        byte[] frame;
        try { frame = TransportFrameCodec.Encode(reply, limits); }
        catch (RemoteStoreException exception) when (exception.Code == RemoteErrorCode.LimitExceeded)
        {
            frame = TransportFrameCodec.Encode(new()
            {
                Kind = WireMessageKind.HelloResult, CorrelationId = reply.CorrelationId, Error = RemoteErrorCode.LimitExceeded
            }, limits);
        }
        await TransportFrameCodec.WriteFramesAsync(stream, frame, WireMessageKind.HelloResult, 1,
            cancellationToken).ConfigureAwait(false);
    }

    private static RemoteErrorCode ValidateHello(WireMessage hello)
    {
        if (hello.Kind is not (WireMessageKind.Hello or WireMessageKind.RecordHello or WireMessageKind.Subscribe or WireMessageKind.Discover or WireMessageKind.DescribeContract) || hello.CorrelationId != 1 || hello.StoreAlias is null
            || hello.Manifest is null || hello.Limits is null || hello.Request is not null
            || hello.Response is not null || hello.Error != RemoteErrorCode.None || hello.TimeoutMilliseconds != 0)
            return RemoteErrorCode.ProtocolError;
        try
        {
            TransportValidation.Alias(hello.StoreAlias);
            hello.Manifest.Validate();
            hello.Limits.Validate();
            TransportValidation.Capabilities(hello.Capabilities);
            return RemoteErrorCode.None;
        }
        catch (ArgumentException) { return RemoteErrorCode.InvalidRequest; }
    }

    private async Task<long> ServeSessionAsync(SslStream stream, IRepositoryRevisionSession store,
        RegisteredStore registered, TransportLimits limits, EncodedStoreCapabilities capabilities, string alias,
        AuthenticatedIdentity? identity, AccountIdentity? actor, DataAccessScope accessScope, string? requestedScope, DateTimeOffset sessionExpiresAt,
        bool negotiated, ITcpQueryExecutor? search, bool keyed, bool commitCursors,
        WireMessage? attached, Action? releaseStore, SharedScopeScheduler.Lease? scheduled, bool committedRead, PointReplies? point)
    {
        long lastId = 1;
        bool updateSubmitted = false;
        var committedPoint = committedRead && attached?.Request?.Command == EncodedStoreCommand.GetMany;
        (string? Expected, string? Next) splitPoint = default;
        var writePolicy = registered.Policy as IDataAccessWritePolicy;
        var records = registered.Registration.RecordEndpoint?.Open(store, accessScope, limits,
            new TcpRecordProofs(_recordSecret!, alias, registered.Registration.Manifest, accessScope, actor!));
        var searches = search?.Open(store, records, accessScope, limits);
        while (!_shutdown.IsCancellationRequested)
        {
            var now = _options.TimeProvider.GetUtcNow();
            var idleBudget = _options.IdleTimeout;
            var sessionRemaining = sessionExpiresAt - now;
            if (sessionRemaining <= TimeSpan.Zero) return 0;
            if (sessionRemaining < idleBudget) idleBudget = sessionRemaining;
            if (identity is not null)
            {
                var remaining = identity.ExpiresAt - now;
                if (remaining <= TimeSpan.Zero) return 0;
                if (remaining < idleBudget) idleBudget = remaining;
            }
            // Tokens may escape into asynchronous policy or storage code. Each phase owns
            // its deadline so shutdown cannot race a reset or cancel an earlier request.
            using var idleDeadline = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            idleDeadline.CancelAfter(idleBudget);
            var idleToken = idleDeadline.Token;
            var isAttached = attached is not null;
            var message = attached ?? await TransportFrameCodec.ReadAsync(stream, limits, idleToken).ConfigureAwait(false);
            attached = null;
            if (message is null) return 0;
            if (message.CorrelationId != lastId + 1 || message.StoreAlias is not null || message.Manifest is not null
                || message.Limits is not null || message.Capabilities != EncodedStoreCapabilities.None
                || message.Response is not null || message.Error != RemoteErrorCode.None)
                throw new RemoteStoreException(RemoteErrorCode.ProtocolError, "Invalid request envelope or sequence.");
            lastId = message.CorrelationId;
            if (negotiated && message.Kind == WireMessageKind.ReleaseLease && message == RepositoryLeaseProtocol.Release(lastId)) return lastId;
            if (message.Kind == WireMessageKind.Close && message.Request is null && message.TimeoutMilliseconds == 0) return 0;
            if (message.Kind != WireMessageKind.Request || message.Request is null || message.TimeoutMilliseconds < 1)
                throw new RemoteStoreException(RemoteErrorCode.ProtocolError, "A storage request is required.");
            var request = message.Request;
            // Retain only the already validated key. A storage adapter can
            // consume the request's array before we learn the response size.
            var splitTarget = isAttached && (committedPoint || scheduled is { ReadOnly: true, IsSearch: false })
                ? request.Keys![1] : null;
            // An explicit size rejection can split the original clock/ID pair
            // once. Consume the permission before validation so a rejected half
            // cannot be skipped. Every half gets the usual independent checks.
            var (expectedKey, nextKey) = splitPoint;
            splitPoint = default;
            // Check before the revision coordinator. A reservation is
            // session state even though it is not a physical mutation.
            if (committedRead && request.Command is not (EncodedStoreCommand.Get or EncodedStoreCommand.GetMany
                    or EncodedStoreCommand.Enumerate or EncodedStoreCommand.Changes or EncodedStoreCommand.Search or EncodedStoreCommand.Ping)
                || updateSubmitted || (committedPoint || scheduled is { ReadOnly: true, SharedSearch: false }) && !isAttached
                    && (expectedKey is null || request is not { Command: EncodedStoreCommand.GetMany, Keys: [var key] } || key != expectedKey)
                || scheduled?.Update is not null && request.Command == EncodedStoreCommand.Search
                || (scheduled?.Update is not null && request.Command == EncodedStoreCommand.ApplyBatch) != message.UpdateHeadroom.HasValue)
                throw new RemoteStoreException(RemoteErrorCode.ProtocolError, "Unexpected command for this repository lease.");
            if (message.UpdateHeadroom.HasValue) request = request with { UpdateHeadroom = message.UpdateHeadroom };
            var requestTelemetry = DatabaseTelemetryScope.Start(_options.Telemetry, DatabaseComponent.TcpHost, TransportTelemetry.Operation(request.Command));
            // TransportFrameCodec.ReadAsync already validated the decoded request against limits.
            now = _options.TimeProvider.GetUtcNow();
            if (identity is not null && identity.ExpiresAt <= now)
            {
                await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.AuthenticationExpired, telemetry: requestTelemetry, point: point).ConfigureAwait(false);
                return 0;
            }
            if (sessionExpiresAt <= now)
            {
                await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.DeadlineExceeded, telemetry: requestTelemetry, point: point).ConfigureAwait(false);
                return 0;
            }
            // Record endpoints return readable domain values. Require explicit read permission
            // for every collection path as well as the individual operation capability.
            var required = request.RequiredCapability;
            if (records is not null && request.Command is (EncodedStoreCommand.Enumerate or EncodedStoreCommand.GetMany or EncodedStoreCommand.Changes))
                required |= EncodedStoreCapabilities.Read;
            var context = new DataAccessContext(identity, alias, requestedScope, required);
            var keyedBatch = keyed && request.Command == EncodedStoreCommand.GetMany;
            if (ResolveScope(registered, context) != accessScope
                || keyedBatch && !AllowsRead(registered, context, accessScope, EncodedStoreCapabilities.Read)
                || request.Command == EncodedStoreCommand.Search && !SearchReadsAllowed(registered, context, accessScope))
            {
                await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.Unauthorized, telemetry: requestTelemetry, point: point).ConfigureAwait(false);
                continue;
            }
            if (identity is not null)
            {
                bool authorized;
                try
                {
                    var check = SessionValidAsync(identity, idleToken);
                    if (point is not null && !check.IsCompleted) check = point.WaitForCheckAsync(stream, check);
                    authorized = await check.ConfigureAwait(false) && _options.AuthorizeIdentity!(identity, alias, required);
                }
                catch { authorized = false; }
                if (!authorized)
                {
                    await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.Unauthorized, telemetry: requestTelemetry, point: point).ConfigureAwait(false);
                    continue;
                }
                // Authorization is application code and may outlast the token's remaining lifetime.
                now = _options.TimeProvider.GetUtcNow();
                if (identity.ExpiresAt <= now)
                {
                    await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.AuthenticationExpired, telemetry: requestTelemetry, point: point).ConfigureAwait(false);
                    return 0;
                }
            }
            if (sessionExpiresAt <= now)
            {
                await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.DeadlineExceeded, telemetry: requestTelemetry, point: point).ConfigureAwait(false);
                return 0;
            }
            if ((capabilities & required) != required)
            {
                await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.UnsupportedCapability, telemetry: requestTelemetry, point: point).ConfigureAwait(false);
                continue;
            }
            // A projection protects the entire alias. No client or compatibility flag can opt
            // out of it. Opaque providers never see record commands or revision preconditions.
            bool searching = request.Command == EncodedStoreCommand.Search;
            if (searching ? searches is null : records is null ? request.IsRecordCommit
                : request.Command is not (EncodedStoreCommand.Get or EncodedStoreCommand.GetMany
                    or EncodedStoreCommand.Enumerate or EncodedStoreCommand.Changes
                    or EncodedStoreCommand.CommitRecords or EncodedStoreCommand.CommitTombstones or EncodedStoreCommand.ReserveRevisions
                    or EncodedStoreCommand.Ping or EncodedStoreCommand.Checkpoint))
            {
                await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.UnsupportedCapability, telemetry: requestTelemetry, point: point).ConfigureAwait(false);
                continue;
            }

            idleDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
            var operationBudget = TimeSpan.FromMilliseconds(
                Math.Min(message.TimeoutMilliseconds, _options.MaximumOperationTimeout.TotalMilliseconds));
            var sessionBudget = sessionExpiresAt - now;
            if (sessionBudget < operationBudget) operationBudget = sessionBudget;
            if (operationBudget <= TimeSpan.Zero)
            {
                await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.DeadlineExceeded, telemetry: requestTelemetry, point: point).ConfigureAwait(false);
                return 0;
            }
            using var operationDeadline = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            operationDeadline.CancelAfter(operationBudget);
            var operationToken = operationDeadline.Token;
            Task<EncodedStoreResponse>? execution = null;
            bool dispatched = false;
            var error = RemoteErrorCode.None;
            EncodedStoreResponse? response = null;
            bool rejectedBeforeCommit = false;
            bool validatingWrite = request.Command == EncodedStoreCommand.ReserveRevisions || request.IsRecordCommit
                || (writePolicy is not null && request.Command is EncodedStoreCommand.Put or EncodedStoreCommand.Delete or EncodedStoreCommand.ApplyBatch);
            try
            {
                PreparedRecordCommit? prepared = null;
                var storageRequest = request;
                if (validatingWrite)
                {
                    if (request.IsRecordCommit)
                    {
                        prepared = await records!.PrepareAsync(request, context, operationToken).ConfigureAwait(false);
                        storageRequest = prepared.Write;
                    }
                    if (request.Command == EncodedStoreCommand.ReserveRevisions)
                    {
                        if (request.Payload is { } import && registered.Registration.RevisionImportPolicy?.AuthorizeImport(
                            context, accessScope, System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(import)) != true)
                            throw new UnauthorizedAccessException("Remote revision import is not authorized.");
                    }
                    // Decoding supplied a private request. Give application policy a detached
                    // view so a retained reference cannot change the bytes sent to storage.
                    else if (writePolicy is not null)
                    {
                        writePolicy.ValidateWrite(context, CloneRequestForPolicy(storageRequest));
                    }
                    if (prepared is not null && !await RecordAccessValidAsync(registered, context, accessScope, operationToken).ConfigureAwait(false))
                        throw new UnauthorizedAccessException();
                    // Application validation cannot extend identity/session lifetime.
                    var validatedAt = _options.TimeProvider.GetUtcNow();
                    if ((identity is not null && identity.ExpiresAt <= validatedAt)
                        || sessionExpiresAt <= validatedAt)
                        throw new UnauthorizedAccessException("The authenticated session expired during validation.");
                    operationToken.ThrowIfCancellationRequested();
                    validatingWrite = false;
                }
                // The positions identify a change feed. A data write grant alone never
                // grants enumeration, and the independent post-commit check can withhold them.
                var acknowledge = commitCursors && store.Reservation is { Imported: false } && BatchCommitReceipt.Eligible(request)
                    && AllowsRead(registered, context, accessScope, EncodedStoreCapabilities.Enumerate);
                if (acknowledge) storageRequest = storageRequest with { CaptureCommitCursors = true };
                bool project = records is not null && request.Command is (EncodedStoreCommand.Get
                    or EncodedStoreCommand.GetMany or EncodedStoreCommand.Enumerate or EncodedStoreCommand.Changes);
                dispatched = true;
                updateSubmitted = scheduled?.Update is not null && request.Command == EncodedStoreCommand.ApplyBatch;
                if (!searching) searches?.Reset();
                var pending = searching ? searches!.ReadAsync(request, operationToken, context)
                    : project ? records!.ReadAsync(request, operationToken)
                    : store.ExecuteAsync(storageRequest, operationToken);
                EncodedStoreResponse result;
                if (pending.IsCompletedSuccessfully)
                {
                    result = pending.Result;
                }
                else
                {
                    execution = pending.AsTask();
                    if (point is not null && !execution.IsCompleted)
                        await point.FlushAdmissionAsync(stream).ConfigureAwait(false);
                    result = execution.IsCompleted
                        ? await execution.ConfigureAwait(false)
                        : await execution.WaitAsync(operationToken).ConfigureAwait(false);
                }
                // Read-only rounds retain their protection through paging and
                // fallback. Two simultaneous searches must never wait to upgrade.
                if (isAttached && scheduled is { IsSearch: true } && !RepositoryLeaseProtocol.IsTerminal(request, result))
                {
                    if (!scheduled.SharedSearch)
                        await scheduled.ContinueSearchExclusivelyAsync(operationToken).ConfigureAwait(false);
                    else if (TcpPhaseTrace.Log.IsEnabled()) TcpPhaseTrace.Log.SearchDrain(0);
                }
                if (committedRead || prepared is not null || project || searching || keyedBatch)
                {
                    // A slow read or commit can outlive the authorization that admitted it.
                    // A failure after dispatching a mutation remains an uncertain outcome.
                    var check = identity is null ? ValueTask.FromResult(false)
                        : RecordAccessValidAsync(registered, context, accessScope, operationToken);
                    if (point is not null && !check.IsCompleted) check = point.WaitForCheckAsync(stream, check);
                    if (identity is null || !await check.ConfigureAwait(false)
                        || keyedBatch && !AllowsRead(registered, context, accessScope, EncodedStoreCapabilities.Read)
                        || searching && !SearchReadsAllowed(registered, context, accessScope))
                        throw new RemoteStoreException(RemoteErrorCode.Unauthorized, "Record access was denied.");
                    var completedAt = _options.TimeProvider.GetUtcNow();
                    if (identity.ExpiresAt <= completedAt || sessionExpiresAt <= completedAt)
                        throw new RemoteStoreException(RemoteErrorCode.AuthenticationExpired, "The authenticated session expired.");
                    operationToken.ThrowIfCancellationRequested();
                }
                if (prepared is not null)
                {
                    TransportValidation.Response(storageRequest, result);
                    if (result.AffectedCount != prepared.Reply.AffectedCount)
                        throw new IOException("Unexpected durable record count.");
                    response = prepared.Reply;
                }
                else
                {
                    if (acknowledge && result.CommitCursors is { } positions)
                    {
                        TransportValidation.Response(request, result);
                        var metadata = context with { RequiredCapabilities = EncodedStoreCapabilities.Enumerate };
                        if (await RecordAccessValidAsync(registered, metadata, accessScope, operationToken).ConfigureAwait(false)
                            && identity!.ExpiresAt > _options.TimeProvider.GetUtcNow()
                            && sessionExpiresAt > _options.TimeProvider.GetUtcNow() && !operationToken.IsCancellationRequested)
                            result = result with { Payload = positions.Encode() };
                    }
                    if (searching || records is not null && !project) TransportValidation.Response(request, result);
                    response = result;
                }
            }
            catch (Exception ex)
            {
                rejectedBeforeCommit = ex is EncodedStoreRequestRejectedException or UpdateRefusedException;
                // Once storage was invoked, generic failures cannot prove that a mutation did not commit.
                error = validatingWrite ? (ex is UnauthorizedAccessException ? RemoteErrorCode.Unauthorized
                        : records is not null && ex is RemoteStoreException { Code: RemoteErrorCode.RevisionConflict or RemoteErrorCode.LimitExceeded } known ? known.Code
                        : ex is OperationCanceledException ? RemoteErrorCode.DeadlineExceeded : RemoteErrorCode.InvalidRequest)
                    : searching && ex is UnauthorizedAccessException ? RemoteErrorCode.Unauthorized
                    : ex is UpdateRefusedException refused ? refused.Code
                    : ex is EncodedStoreRequestRejectedException rejection ? rejection.Code
                    : request.IsMutation ? RemoteErrorCode.OutcomeUnknown
                    : ex is OperationCanceledException ? RemoteErrorCode.DeadlineExceeded
                    : request.Command == EncodedStoreCommand.Changes && ex is NotSupportedException
                        ? RemoteErrorCode.UnsupportedCapability
                    : ex is RemoteStoreException remote ? remote.Code : RemoteErrorCode.StorageFailure;
                // Projection, key resolver and application policy failures can contain private data.
                if (searching) searches!.Reset();
                Report(records is null && !searching ? ex : new RemoteStoreException(error, "Record operation failed."));
            }
            try
            {
                var terminal = isAttached && error == RemoteErrorCode.None && response is not null
                    && RepositoryLeaseProtocol.IsTerminal(request, response);
                error = await SendReplyAsync(stream, limits, lastId, response, error, request.IsMutation, requestTelemetry,
                    terminal ? releaseStore : null, point).ConfigureAwait(false);
                if (error == RemoteErrorCode.None && terminal)
                    return checked(lastId + 1); // Same sequence as an explicit release after the response.
                if (error == RemoteErrorCode.None && nextKey is not null)
                    splitPoint = (nextKey, null);
                else if (error == RemoteErrorCode.LimitExceeded && splitTarget is not null)
                    splitPoint = (RepositoryRevisionStore.ClockKey, splitTarget);
            }
            finally
            {
                // A deadline may complete before the store's durable commit. Keep the alias leased
                // and the work counted against the connection bound until that execution finishes.
                if (execution is { IsCompleted: false })
                {
                    try { await execution.ConfigureAwait(false); }
                    catch (Exception ex) { Report(records is null && !searching ? ex : new IOException("Record operation failed."), record: false); }
                }
                // Even an uncertain outcome invalidates observers after storage has settled.
                if (request.IsMutation && dispatched && !rejectedBeforeCommit) PublishChange(alias, accessScope);
                // A grouped replacement is terminal. Only an explicit lease release or
                // close can follow it. A slow client cannot hold up the next round.
                if (updateSubmitted) releaseStore!();
            }
            if (error is RemoteErrorCode.OutcomeUnknown or RemoteErrorCode.DeadlineExceeded) return 0;
        }
        return 0;
    }

    private static EncodedStoreRequest CloneRequestForPolicy(EncodedStoreRequest storageRequest)
    {
        EncodedMutation[]? mutations = null;
        if (storageRequest.Mutations is { } source)
        {
            mutations = new EncodedMutation[source.Length];
            for (int i = 0; i < source.Length; i++)
            {
                var m = source[i];
                mutations[i] = new EncodedMutation(m.Key, m.Payload?.ToArray());
            }
        }
        return storageRequest with
        {
            Payload = storageRequest.Payload?.ToArray(),
            Mutations = mutations
        };
    }

    internal async Task<RemoteErrorCode> SendReplyAsync(Stream stream, TransportLimits limits, long id,
        EncodedStoreResponse? response, RemoteErrorCode error,
        bool mutation = false, DatabaseTelemetryScope telemetry = default, Action? releaseStore = null, PointReplies? point = null)
    {
        IMemoryOwner<byte> encoded;
        try
        {
            encoded = TransportFrameCodec.RentFrame(new() { Kind = WireMessageKind.Response, CorrelationId = id,
                Response = response, Error = error }, limits);
        }
        catch (RemoteStoreException ex)
        {
            Report(ex);
            error = mutation ? RemoteErrorCode.OutcomeUnknown : RemoteErrorCode.LimitExceeded;
            encoded = TransportFrameCodec.RentFrame(new() { Kind = WireMessageKind.Response, CorrelationId = id,
                Error = error }, limits);
        }
        using var frame = encoded;
        using var replyDeadline = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        replyDeadline.CancelAfter(_options.MaximumOperationTimeout);
        try
        {
            // Only a successful terminal read can release early. At this point all
            // validation is complete and no store-owned bytes escape the lease.
            if (error == RemoteErrorCode.None) releaseStore?.Invoke();
            bool grouped = point is not null && error == RemoteErrorCode.None && releaseStore is not null &&
                await point.TrySendAsync(stream, frame.Memory, checked(id + 1), replyDeadline.Token).ConfigureAwait(false);
            if (!grouped)
            {
                if (point is not null) await point.FlushAdmissionAsync(stream).ConfigureAwait(false);
                await TransportFrameCodec.WriteFramesAsync(stream, frame.Memory, WireMessageKind.Response, 1,
                    replyDeadline.Token).ConfigureAwait(false);
            }
            telemetry.CompleteWithReason(TransportTelemetry.Reason(error), error == RemoteErrorCode.None ? DatabaseOutcome.Success : DatabaseOutcome.Failure,
                TransportTelemetry.Error(error), frame.Memory.Length, recoverable: error == RemoteErrorCode.Busy);
            return error;
        }
        catch (Exception exception) { TransportTelemetry.Fail(telemetry, exception); throw; }
    }

    private void Report(Exception exception, bool record = true)
    {
        if (record) TransportTelemetry.Fail(DatabaseTelemetryScope.Start(_options.Telemetry, DatabaseComponent.TcpHost, DatabaseOperation.Unknown, log: true), exception);
        try { _options.OnError?.Invoke(exception); }
        catch { /* Diagnostics must not change storage or transport outcomes. */ }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock) return new(_disposeTask ??= StopAsync());
    }

    private async Task StopAsync()
    {
        _shutdown.Cancel();
        _listener.Stop();
        foreach (var connection in _connections.Values) connection.Client.Dispose();
        try { await _acceptLoop.ConfigureAwait(false); }
        catch (Exception ex) { Report(ex); }
        try { await Task.WhenAll(_connections.Values.Select(connection => connection.Completion)).ConfigureAwait(false); }
        finally { if (_recordSecret is not null) CryptographicOperations.ZeroMemory(_recordSecret); }
        foreach (var store in _stores.Values)
            if (store.Search is { } search) await search.DisposeAsync().ConfigureAwait(false);
        // Gates intentionally remain valid for concurrent callers completing their finally blocks.
    }
}
