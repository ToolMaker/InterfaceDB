using System.Collections.Concurrent;
using Idb.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Idb.Authentication;

namespace Idb.Transport;

/// <summary>
/// Embeddable TLS listener over host-owned stores. Each alias grants one session lease at a time,
/// preserving the first provider's single-owner model. Stop the host before disposing borrowed stores/certificates.
/// </summary>
public sealed partial class TcpStoreHost : IAsyncDisposable
{
    private sealed record RegisteredStore(TcpStoreRegistration Registration, SemaphoreSlim SessionGate,
        ConcurrentDictionary<string, byte> ScopeSessions, IDataAccessPolicy Policy, byte[]? ContractDescriptorPayload)
    {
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
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _connectionSlots;
    private readonly SemaphoreSlim _subscriptionSlots;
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
            TransportValidation.Capabilities(registration.Store.Capabilities);
            StorageAccessPolicy.ValidateBinding(registration.DeclaredAccess, registration.AccessPolicy);
            var policy = registration.AccessPolicy ?? options.DefaultAccessPolicy ?? UnrestrictedDataAccessPolicy.Instance;
            if (TcpRecordProtocol.IsRecordFormat(registration.Manifest.EnvelopeFormat) != (registration.RecordEndpoint is not null))
                throw new ArgumentException("The record transport format requires a matching server-side record contract.");
            registration.RecordEndpoint?.Validate(registration, policy, options);
            if (policy is IDeclaredStorageAccess && _authentication is null)
                throw new ArgumentException("An attributed store requires an authenticated security identity.");
            if (_authentication?.RequiresDataIsolation == true && policy is UnrestrictedDataAccessPolicy)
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
        _listener = new(options.ListenEndPoint);
        _listener.Start(options.MaximumConnections);
        LocalEndPoint = (IPEndPoint)_listener.LocalEndpoint;
        _acceptLoop = AcceptLoopAsync();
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
        ArgumentNullException.ThrowIfNull(options.Limits);
        if (!options.ServerCertificate.HasPrivateKey) throw new ArgumentException("The server certificate requires a private key.");
        if (options.MaximumConnections is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(options.MaximumConnections));
        if (options.MaximumSubscriptions is { } subscriptions && (subscriptions < 0 || subscriptions >= options.MaximumConnections))
            throw new ArgumentOutOfRangeException(nameof(options.MaximumSubscriptions), "Reserve at least one connection for storage operations.");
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
        var handshakeSettled = false;
        var diagnosticId = DatabaseTelemetryOperation.IsEnabled(_options.Telemetry) ? Guid.NewGuid() : Guid.Empty;
        var connectionTelemetry = DatabaseTelemetryScope.Start(_options.Telemetry, DatabaseComponent.TcpHost, DatabaseOperation.Connect, log: true).WithConnection(diagnosticId);
        RegisteredStore? lease = null;
        RegisteredStore? selected = null;
        string? scopeLease = null;
        var subscriptionReserved = false;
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
                    ClientCertificateRequired = requiresCertificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.Online
                }, handshake.Token).ConfigureAwait(false);
                if (requiresCertificate && (!stream.IsMutuallyAuthenticated || stream.RemoteCertificate is null))
                    throw new AuthenticationException("A client certificate is required.");
                var hello = await MessagePackFrameCodec.ReadAsync(stream, _options.Limits,
                    Math.Min(TransportValidation.MaximumHelloFrameBytes, _options.Limits.MaximumFrameBytes),
                    handshake.Token).ConfigureAwait(false);
                if (hello is null) return;
                var sourceAddress = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (hello.Kind == WireMessageKind.CreateAccount)
                {
                    await ServeAccountCreationAsync(stream, hello, sourceAddress, handshake.Token).ConfigureAwait(false);
                    return;
                }
                var rejection = ValidateHello(hello);
                AuthenticatedIdentity? identity = null;
                DataAccessScope? accessScope = null;
                if (rejection == RemoteErrorCode.None && hello.AuthenticationMode != _options.AuthenticationMode)
                    rejection = RemoteErrorCode.AuthenticationRequired;
                if (rejection == RemoteErrorCode.None && _authentication is not null)
                {
                    if (string.IsNullOrWhiteSpace(hello.AccessToken)) rejection = RemoteErrorCode.AuthenticationRequired;
                    else
                    {
                        try
                        {
                            var credentials = _options.AuthenticationMode == TcpStoreAuthenticationMode.Provider
                                ? ProviderAuthenticationWire.Decode(hello.AccessToken) : new AuthenticationCredentials("jwt", hello.AccessToken);
                            identity = await AuthenticateClientAsync(credentials, sourceAddress, handshake.Token).ConfigureAwait(false);
                            if (_options.AuthenticationMode == TcpStoreAuthenticationMode.Provider && identity is not null)
                                _ = identity.GetAccountIdentity(); // Validate the required account receipt before admitting any store.
                            if (identity?.Principal.Identity?.IsAuthenticated != true
                                || identity.ExpiresAt <= _options.TimeProvider.GetUtcNow()) rejection = RemoteErrorCode.Unauthorized;
                            else if (!await SessionValidAsync(identity, handshake.Token).ConfigureAwait(false)
                                || !_options.AuthorizeIdentity!(identity, hello.StoreAlias!, hello.Capabilities))
                                rejection = RemoteErrorCode.Unauthorized;
                        }
                        catch (AuthenticationBusyException) { rejection = RemoteErrorCode.Busy; }
                        catch (OperationCanceledException) when (handshake.IsCancellationRequested) { throw; }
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
                    else if (hello.StorageAccessId is { } required && required != (candidate.Policy as IDeclaredStorageAccess)?.DeclarationId)
                        rejection = RemoteErrorCode.Unauthorized;
                    else if ((accessScope = ResolveScope(candidate, new(identity, hello.StoreAlias!, hello.RequestedScope, hello.Capabilities))) is null
                        || (hello.ScopeIdentity is not null && hello.ScopeIdentity != accessScope.Identity)) rejection = RemoteErrorCode.Unauthorized;
                    else if (accessScope.Partition.Length != 0 && _options.Limits.MaximumKeyBytes <= ScopedEncodedStore.PrefixBytes) rejection = RemoteErrorCode.LimitExceeded;
                    else if ((candidate.Capabilities & hello.Capabilities) != hello.Capabilities)
                        rejection = RemoteErrorCode.UnsupportedCapability;
                    else if (hello.Kind is WireMessageKind.Discover or WireMessageKind.DescribeContract)
                    {
                        if (hello.Manifest!.ContractIdentity != candidate.Registration.Manifest.ContractIdentity
                            || hello.Capabilities != (EncodedStoreCapabilities.Read | EncodedStoreCapabilities.DurableCommits))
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
                    else if (accessScope.Partition.Length != 0)
                    {
                        scopeLease = accessScope.Partition;
                        if (!candidate.ScopeSessions.TryAdd(scopeLease, 0))
                        {
                            scopeLease = null;
                            rejection = RemoteErrorCode.Busy;
                        }
                        else selected = lease = candidate;
                    }
                    else if (!candidate.SessionGate.Wait(0)) rejection = RemoteErrorCode.Busy;
                    else selected = lease = candidate;
                }
                if (rejection != RemoteErrorCode.None)
                {
                    connectionTelemetry.CompleteWithReason(TransportTelemetry.Reason(rejection), DatabaseOutcome.Failure,
                        TransportTelemetry.Error(rejection), recoverable: rejection == RemoteErrorCode.Busy);
                    connectionTelemetry = default;
                handshakeSettled = true;
                    await MessagePackFrameCodec.WriteAsync(stream, new()
                    {
                        Kind = WireMessageKind.HelloResult, CorrelationId = hello.CorrelationId, Error = rejection
                    }, _options.Limits, handshake.Token).ConfigureAwait(false);
                    return;
                }
                var hostLimits = _options.Limits;
                connectionTelemetry.Complete();
                connectionTelemetry = default;
                handshakeSettled = true;
                if (accessScope!.Partition.Length != 0)
                    hostLimits = hostLimits with { MaximumKeyBytes = hostLimits.MaximumKeyBytes - ScopedEncodedStore.PrefixBytes };
                var limits = hostLimits.Intersect(hello.Limits!);
                if (hello.Kind is WireMessageKind.Discover or WireMessageKind.DescribeContract)
                {
                    var reply = new WireMessage
                    {
                        Kind = WireMessageKind.HelloResult, CorrelationId = 1,
                        Manifest = selected!.Registration.Manifest, Limits = limits, Capabilities = hello.Capabilities,
                        StorageAccessId = hello.StorageAccessId,
                        AuthenticationMode = _options.AuthenticationMode, ScopeIdentity = accessScope!.Identity,
                        AccessToken = ProviderAuthenticationWire.Receipt(_options.AuthenticationMode, identity)
                    };
                    if (hello.Kind == WireMessageKind.DescribeContract)
                    {
                        reply = reply with { Response = new() { Found = true, Payload = selected.ContractDescriptorPayload } };
                        await WriteContractDescriptionAsync(stream, reply, limits, handshake.Token).ConfigureAwait(false);
                    }
                    else await MessagePackFrameCodec.WriteAsync(stream, reply, limits, handshake.Token).ConfigureAwait(false);
                    return;
                }
                if (hello.Kind == WireMessageKind.Subscribe)
                {
                    TransportValidation.ConfigureSubscriptionKeepAlive(client.Client);
                    await ServeSubscriptionAsync(id, stream, limits, hello, selected!, identity, accessScope!, handshake.Token).ConfigureAwait(false);
                    return;
                }
                await MessagePackFrameCodec.WriteAsync(stream, new()
                {
                    Kind = WireMessageKind.HelloResult, CorrelationId = hello.CorrelationId,
                    Manifest = lease!.Registration.Manifest, Limits = limits, Capabilities = hello.Capabilities,
                    StorageAccessId = hello.StorageAccessId,
                    AuthenticationMode = _options.AuthenticationMode, ScopeIdentity = accessScope!.Identity,
                    AccessToken = ProviderAuthenticationWire.Receipt(_options.AuthenticationMode, identity)
                }, limits, handshake.Token).ConfigureAwait(false);
                IEncodedEnvelopeStore endpoint = lease.Registration.Store is IAccessContextEncodedStore contextual
                    ? new AccessContextEncodedStore(contextual, new(identity, hello.StoreAlias!, hello.RequestedScope, hello.Capabilities))
                    : lease.Registration.Store;
                var sessionStore = new RepositoryRevisionStore(new ScopedEncodedStore(endpoint, accessScope!), _options.TimeProvider, limits);
                var sessionExpiresAt = _options.TimeProvider.GetUtcNow() + _options.MaximumSessionLifetime;
                await ServeSessionAsync(stream, sessionStore, limits, hello.Capabilities,
                    hello.StoreAlias!, identity, accessScope!, hello.RequestedScope, sessionExpiresAt).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException or SocketException or ObjectDisposedException)
        {
            TransportTelemetry.Fail(connectionTelemetry, ex);
            if (!_shutdown.IsCancellationRequested && ex is not OperationCanceledException) Report(ex, record: handshakeSettled);
        }
        catch (Exception ex) { TransportTelemetry.Fail(connectionTelemetry, ex); Report(ex, record: handshakeSettled); }
        finally
        {
            DatabaseTelemetryScope.Gauge(_options.Telemetry, DatabaseGauge.Connections, -1);
            DatabaseTelemetryScope.Start(_options.Telemetry, DatabaseComponent.TcpHost, DatabaseOperation.Disconnect, log: true).WithConnection(diagnosticId).Complete();
            if (lease is not null)
            {
                if (scopeLease is null) lease.SessionGate.Release();
                else lease.ScopeSessions.TryRemove(scopeLease, out _);
            }
            if (subscriptionReserved) _subscriptionSlots.Release();
            client.Dispose();
            _connections.TryRemove(id, out _);
            _connectionSlots.Release();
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

    private async ValueTask<bool> RecordAccessValidAsync(DataAccessContext context, DataAccessScope scope, CancellationToken token)
    {
        // An application callback cannot classify a completed write as a pre-commit rejection.
        try
        {
            return context.Identity is { } identity && ResolveScope(_stores[context.StoreAlias], context) == scope
                && await SessionValidAsync(identity, token).ConfigureAwait(false)
                && _options.AuthorizeIdentity!(identity, context.StoreAlias, context.RequiredCapabilities);
        }
        catch { return false; }
    }

    private static async ValueTask WriteContractDescriptionAsync(SslStream stream, WireMessage reply,
        TransportLimits limits, CancellationToken cancellationToken)
    {
        byte[] frame;
        try { frame = MessagePackFrameCodec.Encode(reply, limits); }
        catch (RemoteStoreException exception) when (exception.Code == RemoteErrorCode.LimitExceeded)
        {
            frame = MessagePackFrameCodec.Encode(new()
            {
                Kind = WireMessageKind.HelloResult, CorrelationId = reply.CorrelationId, Error = RemoteErrorCode.LimitExceeded
            }, limits);
        }
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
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

    private async Task ServeSessionAsync(SslStream stream, IRepositoryRevisionSession store,
        TransportLimits limits, EncodedStoreCapabilities capabilities, string alias,
        AuthenticatedIdentity? identity, DataAccessScope accessScope, string? requestedScope, DateTimeOffset sessionExpiresAt)
    {
        long lastId = 1;
        var writePolicy = _stores[alias].Policy as IDataAccessWritePolicy;
        var records = _stores[alias].Registration.RecordEndpoint?.Open(store, accessScope, limits);
        while (!_shutdown.IsCancellationRequested)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            var idleBudget = _options.IdleTimeout;
            var sessionRemaining = sessionExpiresAt - _options.TimeProvider.GetUtcNow();
            if (sessionRemaining <= TimeSpan.Zero) return;
            if (sessionRemaining < idleBudget) idleBudget = sessionRemaining;
            if (identity is not null)
            {
                var remaining = identity.ExpiresAt - _options.TimeProvider.GetUtcNow();
                if (remaining <= TimeSpan.Zero) return;
                if (remaining < idleBudget) idleBudget = remaining;
            }
            idle.CancelAfter(idleBudget);
            var message = await MessagePackFrameCodec.ReadAsync(stream, limits, idle.Token).ConfigureAwait(false);
            if (message is null) return;
            if (message.CorrelationId != lastId + 1 || message.StoreAlias is not null || message.Manifest is not null
                || message.Limits is not null || message.Capabilities != EncodedStoreCapabilities.None
                || message.Response is not null || message.Error != RemoteErrorCode.None)
                throw new RemoteStoreException(RemoteErrorCode.ProtocolError, "Invalid request envelope or sequence.");
            lastId = message.CorrelationId;
            if (message.Kind == WireMessageKind.Close && message.Request is null && message.TimeoutMilliseconds == 0) return;
            if (message.Kind != WireMessageKind.Request || message.Request is null || message.TimeoutMilliseconds < 1)
                throw new RemoteStoreException(RemoteErrorCode.ProtocolError, "A storage request is required.");
            var request = message.Request;
            var requestTelemetry = DatabaseTelemetryScope.Start(_options.Telemetry, DatabaseComponent.TcpHost, TransportTelemetry.Operation(request.Command));
            TransportValidation.Request(request, limits);
            if (identity is not null && identity.ExpiresAt <= _options.TimeProvider.GetUtcNow())
            {
                await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.AuthenticationExpired, telemetry: requestTelemetry).ConfigureAwait(false);
                return;
            }
            if (sessionExpiresAt <= _options.TimeProvider.GetUtcNow())
            {
                await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.DeadlineExceeded, telemetry: requestTelemetry).ConfigureAwait(false);
                return;
            }
            // Record endpoints return readable domain values. Require explicit read permission
            // for every collection path as well as the individual operation capability.
            var required = request.RequiredCapability;
            if (records is not null && request.Command is (EncodedStoreCommand.Enumerate or EncodedStoreCommand.GetMany or EncodedStoreCommand.Changes))
                required |= EncodedStoreCapabilities.Read;
            var context = new DataAccessContext(identity, alias, requestedScope, required);
            if (ResolveScope(_stores[alias], context) != accessScope)
            {
                await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.Unauthorized, telemetry: requestTelemetry).ConfigureAwait(false);
                continue;
            }
            if (identity is not null)
            {
                bool authorized;
                try { authorized = await SessionValidAsync(identity, idle.Token).ConfigureAwait(false)
                    && _options.AuthorizeIdentity!(identity, alias, required); }
                catch { authorized = false; }
                if (!authorized)
                {
                    await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.Unauthorized, telemetry: requestTelemetry).ConfigureAwait(false);
                    continue;
                }
                // Authorization is application code and may outlast the token's remaining lifetime.
                if (identity.ExpiresAt <= _options.TimeProvider.GetUtcNow())
                {
                    await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.AuthenticationExpired, telemetry: requestTelemetry).ConfigureAwait(false);
                    return;
                }
            }
            if (sessionExpiresAt <= _options.TimeProvider.GetUtcNow())
            {
                await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.DeadlineExceeded, telemetry: requestTelemetry).ConfigureAwait(false);
                return;
            }
            if ((capabilities & required) != required)
            {
                await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.UnsupportedCapability, telemetry: requestTelemetry).ConfigureAwait(false);
                continue;
            }
            // A projection protects the entire alias. No client or compatibility flag can opt
            // out of it. Opaque providers never see record commands or revision preconditions.
            if (records is null ? request.IsRecordCommit
                : request.Command is not (EncodedStoreCommand.Get or EncodedStoreCommand.GetMany
                    or EncodedStoreCommand.Enumerate or EncodedStoreCommand.Changes
                    or EncodedStoreCommand.CommitRecords or EncodedStoreCommand.CommitTombstones or EncodedStoreCommand.ReserveRevisions
                    or EncodedStoreCommand.Ping or EncodedStoreCommand.Checkpoint))
            {
                await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.UnsupportedCapability, telemetry: requestTelemetry).ConfigureAwait(false);
                continue;
            }

            using var operation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            var operationBudget = TimeSpan.FromMilliseconds(
                Math.Min(message.TimeoutMilliseconds, _options.MaximumOperationTimeout.TotalMilliseconds));
            var sessionBudget = sessionExpiresAt - _options.TimeProvider.GetUtcNow();
            if (sessionBudget < operationBudget) operationBudget = sessionBudget;
            if (operationBudget <= TimeSpan.Zero)
            {
                await SendReplyAsync(stream, limits, lastId, null, RemoteErrorCode.DeadlineExceeded, telemetry: requestTelemetry).ConfigureAwait(false);
                return;
            }
            operation.CancelAfter(operationBudget);
            Task<EncodedStoreResponse>? execution = null;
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
                        prepared = await records!.PrepareAsync(request, context, operation.Token).ConfigureAwait(false);
                        storageRequest = prepared.Write;
                    }
                    if (request.Command == EncodedStoreCommand.ReserveRevisions)
                    {
                        if (request.Payload is { } import && _stores[alias].Registration.RevisionImportPolicy?.AuthorizeImport(
                            context, accessScope, System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(import)) != true)
                            throw new UnauthorizedAccessException("Remote revision import is not authorized.");
                    }
                    // Decoding supplied a private request. Give application policy a detached
                    // view so a retained reference cannot change the bytes sent to storage.
                    else writePolicy?.ValidateWrite(context, storageRequest with
                    {
                        Payload = storageRequest.Payload?.ToArray(),
                        Mutations = storageRequest.Mutations?.Select(m => new EncodedMutation(m.Key, m.Payload?.ToArray())).ToArray()
                    });
                    if (prepared is not null && !await RecordAccessValidAsync(context, accessScope, operation.Token).ConfigureAwait(false))
                        throw new UnauthorizedAccessException();
                    // Application validation cannot extend identity/session lifetime.
                    if ((identity is not null && identity.ExpiresAt <= _options.TimeProvider.GetUtcNow())
                        || sessionExpiresAt <= _options.TimeProvider.GetUtcNow())
                        throw new UnauthorizedAccessException("The authenticated session expired during validation.");
                    operation.Token.ThrowIfCancellationRequested();
                    validatingWrite = false;
                }
                bool project = records is not null && request.Command is (EncodedStoreCommand.Get
                    or EncodedStoreCommand.GetMany or EncodedStoreCommand.Enumerate or EncodedStoreCommand.Changes);
                execution = (project ? records!.ReadAsync(request, operation.Token)
                    : store.ExecuteAsync(storageRequest, operation.Token)).AsTask();
                var result = await execution.WaitAsync(operation.Token).ConfigureAwait(false);
                if (prepared is not null || project)
                {
                    // A slow read or commit can outlive the authorization that admitted it.
                    // A failure after dispatching a mutation remains an uncertain outcome.
                    if (identity is null || !await RecordAccessValidAsync(context, accessScope, operation.Token).ConfigureAwait(false))
                        throw new RemoteStoreException(RemoteErrorCode.Unauthorized, "Record access was denied.");
                    if (identity.ExpiresAt <= _options.TimeProvider.GetUtcNow() || sessionExpiresAt <= _options.TimeProvider.GetUtcNow())
                        throw new RemoteStoreException(RemoteErrorCode.AuthenticationExpired, "The authenticated session expired.");
                    operation.Token.ThrowIfCancellationRequested();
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
                    if (records is not null && !project) TransportValidation.Response(request, result);
                    response = result;
                }
            }
            catch (Exception ex)
            {
                rejectedBeforeCommit = ex is EncodedStoreRequestRejectedException;
                // Once storage was invoked, generic failures cannot prove that a mutation did not commit.
                error = validatingWrite ? (ex is UnauthorizedAccessException ? RemoteErrorCode.Unauthorized
                        : records is not null && ex is RemoteStoreException { Code: RemoteErrorCode.RevisionConflict or RemoteErrorCode.LimitExceeded } known ? known.Code
                        : ex is OperationCanceledException ? RemoteErrorCode.DeadlineExceeded : RemoteErrorCode.InvalidRequest)
                    : ex is EncodedStoreRequestRejectedException rejection ? rejection.Code
                    : request.IsMutation ? RemoteErrorCode.OutcomeUnknown
                    : ex is OperationCanceledException ? RemoteErrorCode.DeadlineExceeded
                    : request.Command == EncodedStoreCommand.Changes && ex is NotSupportedException
                        ? RemoteErrorCode.UnsupportedCapability
                    : ex is RemoteStoreException remote ? remote.Code : RemoteErrorCode.StorageFailure;
                // Projection, key resolver and application policy failures can contain private data.
                Report(records is null ? ex : new RemoteStoreException(error, "Record operation failed."));
            }
            try
            {
                await SendReplyAsync(stream, limits, lastId, response, error, request.IsMutation, telemetry: requestTelemetry).ConfigureAwait(false);
            }
            finally
            {
                // A deadline may complete before the store's durable commit. Keep the alias leased
                // and the work counted against the connection bound until that execution finishes.
                if (execution is { IsCompleted: false })
                {
                    try { await execution.ConfigureAwait(false); }
                    catch (Exception ex) { Report(records is null ? ex : new IOException("Record operation failed."), record: false); }
                }
                // Even an uncertain outcome invalidates observers after storage has settled.
                if (request.IsMutation && execution is not null && !rejectedBeforeCommit) PublishChange(alias, accessScope);
            }
            if (error is RemoteErrorCode.OutcomeUnknown or RemoteErrorCode.DeadlineExceeded) return;
        }
    }

    private async Task SendReplyAsync(SslStream stream, TransportLimits limits, long id,
        EncodedStoreResponse? response, RemoteErrorCode error, bool mutation = false, DatabaseTelemetryScope telemetry = default)
    {
        byte[] frame;
        try
        {
            frame = MessagePackFrameCodec.Encode(new() { Kind = WireMessageKind.Response, CorrelationId = id,
                Response = response, Error = error }, limits);
        }
        catch (RemoteStoreException ex)
        {
            Report(ex);
            error = mutation ? RemoteErrorCode.OutcomeUnknown : RemoteErrorCode.LimitExceeded;
            frame = MessagePackFrameCodec.Encode(new() { Kind = WireMessageKind.Response, CorrelationId = id,
                Error = error }, limits);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        deadline.CancelAfter(_options.MaximumOperationTimeout);
        try
        {
            await stream.WriteAsync(frame, deadline.Token).ConfigureAwait(false);
            telemetry.CompleteWithReason(TransportTelemetry.Reason(error), error == RemoteErrorCode.None ? DatabaseOutcome.Success : DatabaseOutcome.Failure,
                TransportTelemetry.Error(error), frame.Length, recoverable: error == RemoteErrorCode.Busy);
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
        await Task.WhenAll(_connections.Values.Select(connection => connection.Completion)).ConfigureAwait(false);
        // Gates intentionally remain valid for concurrent callers completing their finally blocks.
    }
}
