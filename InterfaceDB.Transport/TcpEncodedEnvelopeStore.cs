// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Networking.Tcp.Accounts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Networking.Tcp;

/// <summary>
/// A TLS session bound to one configured store alias. Requests are serialized; a failed session
/// must be explicitly replaced. Mutations are never automatically replayed.
/// </summary>
public sealed partial class TcpEncodedEnvelopeStore : ITcpRepositoryLease, Engine.Storage.IStorageCommitBarrier
{
    private readonly RepositoryTransport _transport;
    private Action<RepositoryTransport, TimeSpan>? _onReleased;
    private SslStream _stream => _transport.Stream;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly TimeSpan _operationTimeout;
    private readonly int _operationTimeoutMilliseconds;
    private readonly IDatabaseTelemetry? _telemetry;
    private CancellationTokenSource? _reusableDeadline;
    private long _correlationId = 1;
    private EncodedStoreRequest? _attachedRead;
    private bool _releaseSent;
    private long _releaseStartedAt;
    EncodedStoreRequest? ITcpRepositoryLease.AttachedRead => _attachedRead;
    private int _disposed;
    private int _broken;
    private Guid DiagnosticConnectionId { get; init; }
    private DateTimeOffset? SubscriptionTokenExpiry { get; init; }

    private TcpEncodedEnvelopeStore(RepositoryTransport transport, TcpStoreClientOptions options,
        TransportLimits limits, EncodedStoreCapabilities capabilities)
    {
        _transport = transport;
        _operationTimeout = options.OperationTimeout;
        _operationTimeoutMilliseconds = checked((int)Math.Ceiling(options.OperationTimeout.TotalMilliseconds));
        _telemetry = options.Telemetry;
        Limits = limits;
        Capabilities = capabilities;
    }

    /// <summary>Request a checkpoint on this same live session. A failure leaves durability unconfirmed.</summary>
    public async ValueTask FlushCommitsAsync(CancellationToken cancellationToken = default)
        => _ = await ExecuteAsync(new() { Command = EncodedStoreCommand.Checkpoint }, cancellationToken).ConfigureAwait(false);

    public CompatibilityManifest RemoteManifest { get; private init; } = null!;
    public string ScopeIdentity { get; private init; } = null!;
    bool ITcpRepositoryLease.SupportsServerSearch => ServerSearch;
    bool ITcpRepositoryLease.SupportsKeyedReads => KeyedReads;
    private bool KeyedReads { get; init; }
    private bool CommitCursors { get; init; }
    private UpdatePipeline? Pipeline { get; init; }
    private bool ServerSearch { get; init; }
    public AccountIdentity? AccountIdentity { get; private init; }
    public static async ValueTask<CompatibilityManifest> DiscoverAsync(TcpStoreClientOptions options, CancellationToken token = default)
        => (await DiscoverStoreAsync(options, token).ConfigureAwait(false)).Manifest;

    public static async ValueTask<TcpStoreDescriptor> DiscoverStoreAsync(TcpStoreClientOptions options, CancellationToken token = default)
    {
        await using var discovery = await ConnectCoreAsync(options with
            { RequiredCapabilities = EncodedStoreCapabilities.Read | TransportValidation.CommitCapability(options.RequiredCapabilities) }, false, token, true).ConfigureAwait(false);
        return new(discovery.RemoteManifest, discovery.ScopeIdentity) { AccountIdentity = discovery.AccountIdentity };
    }
    /// <summary>Fetches an opted-in schema using the existing authentication and data access policy.</summary>
    public static async ValueTask<TcpContractDescription> DescribeContractAsync(TcpStoreClientOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        await using var connection = await ConnectCoreAsync(options with
            { RequiredCapabilities = EncodedStoreCapabilities.Read | TransportValidation.CommitCapability(options.RequiredCapabilities) },
            WireMessageKind.DescribeContract, cancellationToken).ConfigureAwait(false);
        return new(connection.RemoteManifest, connection._contractDescriptor!);
    }

    private ContractDescriptor? _contractDescriptor;
    public TransportLimits Limits { get; }
    public EncodedStoreCapabilities Capabilities { get; }

    public static ValueTask<TcpEncodedEnvelopeStore> ConnectAsync(TcpStoreClientOptions options,
        CancellationToken cancellationToken = default) => ConnectCoreAsync(options, false, cancellationToken);

    internal static ValueTask<TcpEncodedEnvelopeStore> ConnectCoreAsync(TcpStoreClientOptions options,
        bool subscription, CancellationToken cancellationToken, bool discovery = false)
        => ConnectCoreAsync(options, discovery ? WireMessageKind.Discover
            : subscription ? WireMessageKind.Subscribe
            : TcpRecordProtocol.IsRecordFormat(options?.Manifest?.EnvelopeFormat) ? WireMessageKind.RecordHello
            : WireMessageKind.Hello, cancellationToken);

    internal static async ValueTask<ITcpRepositoryLease> OpenDiscoveryLeaseAsync(TcpStoreClientOptions options,
        Action<RepositoryTransport, TimeSpan> onReleased, CancellationToken token)
    {
        var discovery = await ConnectCoreAsync(options with
            { RequiredCapabilities = EncodedStoreCapabilities.Read | TransportValidation.CommitCapability(options.RequiredCapabilities) },
            WireMessageKind.Discover, token, offerReuse: true).ConfigureAwait(false);
        if (discovery._transport.ConnectionLoginAccepted) discovery._onReleased = onReleased;
        return discovery;
    }

    internal static async ValueTask<TcpEncodedEnvelopeStore> OpenRepositoryLeaseAsync(TcpStoreClientOptions options,
        RepositoryTransport? previous, Action<RepositoryTransport, TimeSpan> onReleased, CancellationToken token)
    {
        var lease = await ConnectCoreAsync(options, TcpRecordProtocol.IsRecordFormat(options.Manifest.EnvelopeFormat)
            ? WireMessageKind.RecordHello : WireMessageKind.Hello, token, offerReuse: true, previous).ConfigureAwait(false);
        if (options.ReuseRepositoryConnections) lease._onReleased = onReleased;
        return lease;
    }

    private static ValueTask<TcpEncodedEnvelopeStore> ConnectCoreAsync(TcpStoreClientOptions options,
        WireMessageKind helloKind, CancellationToken cancellationToken, bool offerReuse = false, RepositoryTransport? previous = null)
        => options is null ? ValueTask.FromException<TcpEncodedEnvelopeStore>(new ArgumentNullException(nameof(options)))
            : !DatabaseTelemetryOperation.IsEnabled(options.Telemetry) ? ConnectCoreAsyncUnobserved(options, helloKind, cancellationToken, offerReuse, previous)
            : ConnectCoreAsyncObserved(options, helloKind, cancellationToken, offerReuse, previous);

    private static ValueTask<TcpEncodedEnvelopeStore> ConnectCoreAsyncObserved(TcpStoreClientOptions options,
        WireMessageKind helloKind, CancellationToken cancellationToken, bool offerReuse, RepositoryTransport? previous)
    {
        var id = Guid.NewGuid();
        return TransportTelemetry.ObserveAsync(options.Telemetry, DatabaseComponent.TcpClient, DatabaseOperation.Connect,
                () => ConnectCoreAsyncUnobserved(options, helloKind, cancellationToken, offerReuse, previous, id), log: true, connectionId: id);
    }

    private static async ValueTask<TcpEncodedEnvelopeStore> ConnectCoreAsyncUnobserved(TcpStoreClientOptions options,
        WireMessageKind helloKind, CancellationToken cancellationToken, bool offerReuse, RepositoryTransport? previous, Guid diagnosticId = default)
    {
        var subscription = helloKind == WireMessageKind.Subscribe;
        var describe = helloKind == WireMessageKind.DescribeContract;
        var discovery = helloKind == WireMessageKind.Discover || describe;
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Host);
        if (options.Port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(options.Port));
        ArgumentNullException.ThrowIfNull(options.Manifest);
        ArgumentNullException.ThrowIfNull(options.Limits);
        if (!Enum.IsDefined(options.AuthenticationMode)) throw new ArgumentOutOfRangeException(nameof(options.AuthenticationMode));
        if (options.UseDiscoveryLogin && !options.UseConnectionLogin)
            throw new ArgumentException("Discovery login requires a connection login.");
        if (options.UseInlineReads && !options.UseConnectionLogin)
            throw new ArgumentException("Inline reads require a connection login.");
        if (options.UseConnectionLogin && (options.AuthenticationMode != TcpStoreAuthenticationMode.Provider
            || !options.ReuseRepositoryConnections))
            throw new ArgumentException("A connection login requires Provider mode and repository connection reuse.");
        if (TransportValidation.RequiresCertificate(options.AuthenticationMode) && options.ClientCertificate is null)
            throw new ArgumentException("This authentication mode requires a client certificate.");
        if (options.ClientCertificate is { HasPrivateKey: false }) throw new ArgumentException("The client certificate requires a private key.");
        if (!TransportValidation.RequiresToken(options.AuthenticationMode) && options.TokenProvider is not null)
            throw new ArgumentException("A token provider requires a JWT authentication mode.");
        if (options.AuthenticationMode == TcpStoreAuthenticationMode.Provider) ArgumentNullException.ThrowIfNull(options.CredentialsProvider);
        else if (options.CredentialsProvider is not null || options.ExpectedAccountIdentity is not null || options.AccountSession is not null)
            throw new ArgumentException("Provider credentials and account binding require Provider mode.");
        TransportValidation.Alias(options.StoreAlias);
        if (options.RequestedScope is not null) TransportValidation.ControlString(options.RequestedScope, false);
        if (options.ExpectedScopeIdentity is not null) TransportValidation.ControlString(options.ExpectedScopeIdentity, false);
        options.Manifest.Validate();
        options.Limits.Validate();
        TransportValidation.Capabilities(options.RequiredCapabilities);
        TransportValidation.Duration(options.ConnectTimeout, nameof(options.ConnectTimeout));
        TransportValidation.Duration(options.OperationTimeout, nameof(options.OperationTimeout));

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.ConnectTimeout);
        RepositoryTransport? transport = null;
        try
        {
            var token = options.TokenProvider is null ? null
                : await options.TokenProvider.GetAccessTokenAsync(deadline.Token).ConfigureAwait(false);
            if (token is not null && (string.IsNullOrWhiteSpace(token.Value)
                || System.Text.Encoding.UTF8.GetByteCount(token.Value) > TransportValidation.MaximumAccessTokenBytes))
                throw new ArgumentException("The access token is missing or exceeds the transport limit.");
            var discoveryLogin = offerReuse && helloKind == WireMessageKind.Discover
                && options.UseDiscoveryLogin && options.UseConnectionLogin;
            var endpoint = options.ResolveEndpoint();
            if (previous is not null && previous.Endpoint == endpoint && previous.CanReuse)
                transport = previous;
            else
            {
                previous?.Dispose();
                transport = await OpenTransportAsync(options, endpoint, subscription, offerReuse, deadline.Token).ConfigureAwait(false);
            }

            // A continuation exists only on the exact TLS socket that accepted this login.
            // A replacement socket must start with fresh credentials, even on an idle close.
            async ValueTask<string?> AuthenticationAsync(RepositoryTransport socket)
            {
                var continuing = socket.ConnectionLoginAccepted;
                if (continuing && (!options.UseConnectionLogin || options.ExpectedAccountIdentity is null
                    || options.AccountSession is { } guard
                        && await guard.GetCurrentAccountAsync(deadline.Token).ConfigureAwait(false) != options.ExpectedAccountIdentity))
                    throw new UnauthorizedAccessException("The current login no longer belongs to this repository.");
                return options.AuthenticationMode != TcpStoreAuthenticationMode.Provider ? token?.Value
                    : continuing ? null : ProviderAuthenticationWire.Encode(
                        await options.CredentialsProvider!.GetCredentialsAsync(deadline.Token).ConfigureAwait(false));
            }
            string? updateKey = null;
            var requested = discovery
                ? discoveryLogin ? RepositoryFeatures.ConnectionLogin : RepositoryFeatures.None
                : RepositoryLeaseProtocol.Requested(options);
            RepositoryFeatures Features(RepositoryTransport socket) => !socket.LeasesNegotiated
                ? RepositoryFeatures.None
                : requested | (updateKey is null ? RepositoryFeatures.None : RepositoryFeatures.ConcurrentUpdate);
            EncodedStoreRequest? attached = null;
            ValueTask<WireMessage> AdmitAsync(RepositoryTransport socket, string? credentials)
                => ExchangeHelloAsync(socket.Stream, options, helloKind, credentials, deadline.Token,
                    Features(socket), attached, updateKey);
            // Do not treat failures in the account guard or credential source as stale sockets.
            var authenticationData = await AuthenticationAsync(transport).ConfigureAwait(false);
            if (options.UseInlineReads && transport.ConnectionLoginAccepted && transport.ReadBinding is { } binding
                && binding.Matches(options)
                && helloKind == WireMessageKind.Hello
                && options.PrepareInlineRead is { } prepare)
            {
                // No work is sent before local account binding. Keep ample space for the
                // ordinary manifest and scope fields, including UTF-8 expansion.
                var previousLimits = binding.Limits;
                var allowed = transport.Features & requested;
                if (previousLimits.MaximumFrameBytes >= 32 * 1024 && prepare(previousLimits, allowed) is { } read
                    && RepositoryLeaseProtocol.CanAttach(read, allowed))
                {
                    TransportValidation.Request(read, previousLimits);
                    attached = read;
                }
            }
            // Only offer a key on a previously bound, authenticated TLS session. A hint is
            // neither a command nor permission to access the record. A fresh socket omits it.
            if (attached is null && options.NegotiateConcurrentUpdates && transport.ConnectionLoginAccepted
                && helloKind == WireMessageKind.Hello
                && transport.ReadBinding is { } bound && bound.Matches(options)
                && bound.Limits.MaximumFrameBytes >= 32 * 1024
                && (requested & RepositoryFeatures.KeyedReads) != 0
                && (options.RequiredCapabilities & UpdateRound.RequiredOperations) == UpdateRound.RequiredOperations
                && options.PrepareUpdateKey?.Invoke() is { } key && !string.IsNullOrWhiteSpace(key)
                && key != RepositoryRevisionStore.ClockKey && ScopedEncodedStore.IsUnpartitioned(key)
                && System.Text.Encoding.UTF8.GetByteCount(key) <= bound.Limits.MaximumKeyBytes)
                updateKey = key;
            var attachedAt = attached is null && !discoveryLogin ? 0 : Environment.TickCount64;
            WireMessage reply;
            try
            {
                reply = await AdmitAsync(transport, authenticationData).ConfigureAwait(false);
            }
            catch (Exception ex) when (attached is null && ReferenceEquals(previous, transport) && !deadline.IsCancellationRequested
                && ex is not RemoteStoreException && ex is (EndOfStreamException or SocketException or IOException { InnerException: SocketException }))
            {
                updateKey = null;
                var wasContinuation = transport.ConnectionLoginAccepted;
                transport.Dispose();
                transport = await OpenTransportAsync(options, endpoint, subscription, offerReuse, deadline.Token).ConfigureAwait(false);
                if (wasContinuation) authenticationData = await AuthenticationAsync(transport).ConfigureAwait(false);
                reply = await AdmitAsync(transport, authenticationData).ConfigureAwait(false);
            }
            if (reply.Kind != WireMessageKind.HelloResult || reply.CorrelationId != 1
                || (reply.Features & ~Features(transport)) != 0
                || reply.Request is not null || (!describe && reply.Response is not null) || reply.StoreAlias is not null
                || reply.TimeoutMilliseconds != 0 || (reply.AccessToken is not null && options.AuthenticationMode != TcpStoreAuthenticationMode.Provider) || reply.RequestedScope is not null)
                throw new RemoteStoreException(RemoteErrorCode.ProtocolError, "Invalid handshake response.");
            if (reply.Error == RemoteErrorCode.AccountChanged && ReferenceEquals(previous, transport))
                throw new UnauthorizedAccessException("The connection authenticated a different account.");
            ThrowRemoteError(reply.Error);
            if (reply.StorageAccessId != options.RequiredStorageAccess)
                throw new RemoteStoreException(RemoteErrorCode.Unauthorized, "The server did not confirm the required repository access.");
            if (string.IsNullOrWhiteSpace(reply.ScopeIdentity) || (options.ExpectedScopeIdentity is not null && options.ExpectedScopeIdentity != reply.ScopeIdentity)
                || reply.AuthenticationMode != options.AuthenticationMode
                || reply.Manifest is null || (!discovery && reply.Manifest != options.Manifest) || (discovery && reply.Manifest.ContractIdentity != options.Manifest.ContractIdentity) || reply.Limits is null
                || reply.Capabilities != options.RequiredCapabilities
                || reply.Limits != options.Limits.Intersect(reply.Limits))
                throw new RemoteStoreException(RemoteErrorCode.IncompatibleManifest, "The host did not accept the requested compatibility and resource limits.");
            reply.Limits.Validate();
            var account = options.AuthenticationMode == TcpStoreAuthenticationMode.Provider ? ProviderAuthenticationWire.ReadReceipt(reply.AccessToken) : null;
            if ((options.ExpectedAccountIdentity is not null && options.ExpectedAccountIdentity != account)
                || (options.AccountSession is not null && await options.AccountSession.GetCurrentAccountAsync(deadline.Token).ConfigureAwait(false) != account))
                throw new UnauthorizedAccessException("The connection authenticated a different account.");
            var login = (reply.Features & RepositoryFeatures.ConnectionLogin) != 0;
            if (ReferenceEquals(previous, transport) && transport.ConnectionLoginAccepted != login)
                throw new RemoteStoreException(RemoteErrorCode.ProtocolError, "A connection cannot change its login agreement.");
            if (attached is not null && (reply.Limits != transport.ReadBinding?.Limits
                || !RepositoryLeaseProtocol.CanAttach(attached, reply.Features)))
                throw new RemoteStoreException(RemoteErrorCode.ProtocolError, "The attached read agreement changed.");
            transport.Features = reply.Features;
            if (!discovery && login && (options.UseInlineReads || options.NegotiateConcurrentUpdates))
                transport.ReadBinding ??= new(options.StoreAlias, reply.Manifest, options.RequiredStorageAccess,
                    options.RequestedScope, reply.ScopeIdentity, account!, options.RequiredCapabilities, options.Limits, reply.Limits);
            return new TcpEncodedEnvelopeStore(transport, options, reply.Limits, reply.Capabilities)
                { _attachedRead = attached, _releaseStartedAt = attachedAt, _releaseSent = discovery && login,
                    RemoteManifest = reply.Manifest,
                    ScopeIdentity = reply.ScopeIdentity, AccountIdentity = account,
                    ServerSearch = (reply.Features & RepositoryFeatures.Search) != 0,
                    KeyedReads = (reply.Features & RepositoryFeatures.KeyedReads) != 0,
                    CommitCursors = (reply.Features & RepositoryFeatures.CommitCursors) != 0,
                    Pipeline = (reply.Features & RepositoryFeatures.ConcurrentUpdate) != 0 && updateKey is not null
                        ? new(updateKey) : null,
                    _contractDescriptor = describe ? ContractDescriptorWire.Decode(reply.Response, reply.Manifest, reply.Limits) : null,
                    DiagnosticConnectionId = diagnosticId, SubscriptionTokenExpiry = subscription ? SubscriptionExpiry(token) : null };
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            transport?.Dispose();
            throw new TimeoutException("Connecting to the remote store timed out.", ex);
        }
        catch
        {
            transport?.Dispose();
            throw;
        }
    }

    private static async ValueTask<RepositoryTransport> OpenTransportAsync(TcpStoreClientOptions options,
        (string Host, int Port) endpoint, bool subscription, bool offerReuse, CancellationToken token)
    {
        var tcp = new TcpClient { NoDelay = true };
        SslStream? stream = null;
        try
        {
            if (subscription) TransportValidation.ConfigureSubscriptionKeepAlive(tcp.Client);
            await tcp.ConnectAsync(endpoint.Host, endpoint.Port, token).ConfigureAwait(false);
            var transport = new TlsHandshakeStream(tcp.GetStream());
            stream = new SslStream(transport, false, options.ServerCertificateValidation);
            try
            {
                await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    ApplicationProtocols = RepositoryLeaseProtocol.Offer(offerReuse),
                    TargetHost = options.TargetHost ?? options.Host,
                    ClientCertificates = options.ClientCertificate is null ? new() : new() { options.ClientCertificate },
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.Online
                }, token).ConfigureAwait(false);
            }
            catch (IOException exception) when (exception.GetType() == typeof(IOException)
                && exception.InnerException is null && transport.PeerClosedWithoutResponse)
            {
                // A host can accept TCP just before stopping and close before replying to TLS.
                // Only an observed empty close is an outage: TLS alerts, certificate rejection,
                // partial handshakes and other IO failures retain their original classification.
                throw new EndOfStreamException("The server closed before sending a TLS response.", exception);
            }
            transport.CompleteHandshake();
            return new(tcp, stream, endpoint, offerReuse && RepositoryLeaseProtocol.Negotiated(stream));
        }
        catch
        {
            stream?.Dispose();
            tcp.Dispose();
            throw;
        }
    }

    private static async ValueTask<WireMessage> ExchangeHelloAsync(SslStream stream, TcpStoreClientOptions options,
        WireMessageKind helloKind, string? authenticationData, CancellationToken cancellationToken,
        RepositoryFeatures features = RepositoryFeatures.None, EncodedStoreRequest? attached = null, string? updateKey = null)
    {
        await TransportFrameCodec.WriteAsync(stream, new WireMessage
        {
            Kind = helloKind,
            UpdateKey = updateKey,
            Request = attached,
            TimeoutMilliseconds = attached is null ? 0 : checked((int)Math.Ceiling(options.OperationTimeout.TotalMilliseconds)),
            Features = features,
            CorrelationId = 1,
            StoreAlias = options.StoreAlias,
            Manifest = options.Manifest,
            Limits = options.Limits,
            Capabilities = options.RequiredCapabilities,
            AuthenticationMode = options.AuthenticationMode,
            AccessToken = authenticationData, RequestedScope = options.RequestedScope, ScopeIdentity = options.ExpectedScopeIdentity,
            StorageAccessId = options.RequiredStorageAccess
        }, options.Limits, cancellationToken).ConfigureAwait(false);
        return await ReadReplyAsync(stream, options.Limits,
            helloKind == WireMessageKind.DescribeContract ? Math.Min(options.Limits.MaximumFrameBytes, ContractDescriptorWire.MaximumFrameBytes) : options.Limits.MaximumFrameBytes,
            cancellationToken, TcpPhaseTrace.Admission, dependent: true).ConfigureAwait(false)
            ?? throw new EndOfStreamException("The server closed during compatibility negotiation.");
    }

    public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request,
        CancellationToken cancellationToken = default)
    {
        var telemetry = DatabaseTelemetryScope.Start(_telemetry, DatabaseComponent.TcpClient, request is null ? DatabaseOperation.Unknown : TransportTelemetry.Operation(request.Command), log: true).WithConnection(DiagnosticConnectionId);
        try
        {
        ThrowIfUnavailable();
        ArgumentNullException.ThrowIfNull(request);
        TransportValidation.Request(request, Limits);
        if (request.Command == EncodedStoreCommand.Search && !ServerSearch)
            throw new RemoteStoreException(RemoteErrorCode.UnsupportedCapability, "Server search was not negotiated.");
        if ((Capabilities & request.RequiredCapability) != request.RequiredCapability)
            throw new RemoteStoreException(RemoteErrorCode.UnsupportedCapability, "The negotiated store does not support this operation.");
        CancellationTokenSource? ownedDeadline = null;
        CancellationToken deadlineToken;
        var acquired = false;
        var sent = false;
        var usingReusableDeadline = false;
        try
        {
            if (!cancellationToken.CanBeCanceled && _requestGate.Wait(0))
            {
                acquired = true;
                var reusable = _reusableDeadline;
                if (reusable is null || !reusable.TryReset())
                {
                    reusable?.Dispose();
                    reusable = _reusableDeadline = new CancellationTokenSource();
                }
                reusable.CancelAfter(_operationTimeout);
                deadlineToken = reusable.Token;
                usingReusableDeadline = true;
            }
            else
            {
                ownedDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                ownedDeadline.CancelAfter(_operationTimeout);
                deadlineToken = ownedDeadline.Token;
                await _requestGate.WaitAsync(deadlineToken).ConfigureAwait(false);
                acquired = true;
            }
            ThrowIfUnavailable();
            deadlineToken.ThrowIfCancellationRequested();
            if ((Pipeline?.Take(request) ?? _insert?.Take(request)) is { } grant)
            {
                // Already received in sequence and shape-checked against this exact request.
                // Preserve the original operation's remote error.
                if (grant.Error != RemoteErrorCode.None) BreakConnection();
                ThrowRemoteError(grant.Error);
                telemetry.Complete(0);
                return grant.Response!;
            }
            var id = checked(_correlationId + 1);
            // An attached command has already been sent. Only its exact prepared request
            // can consume this reply. Never follow an implicit release with another command.
            var attached = _attachedRead;
            if (_releaseSent || (attached is not null && (id != 2 || attached != request)))
                throw new InvalidOperationException("The operation does not match the active repository lease.");
            bool reserve = Pipeline?.CanReserveWith(request) == true;
            bool prepare = _insert?.CanPrepare(request, id) == true;
            bool release = _onReleased is not null
                && (Pipeline?.CanReleaseWith(request) == true || _insert?.CanReleaseWith(request) == true);
            var outgoing = attached is not null ? null : new WireMessage
            {
                Kind = WireMessageKind.Request, CorrelationId = id, Request = request,
                UpdateHeadroom = Pipeline is not null ? request.UpdateHeadroom : null,
                TimeoutMilliseconds = _operationTimeoutMilliseconds
            };
            var follow = reserve || prepare ? new WireMessage
            {
                Kind = WireMessageKind.Request, CorrelationId = checked(id + 1),
                Request = prepare ? InsertPipeline.Clock : UpdatePipeline.SingleRevision,
                TimeoutMilliseconds = _operationTimeoutMilliseconds
            } : release ? RepositoryLeaseProtocol.Release(checked(id + 1)) : null;
            var third = prepare ? new WireMessage
            {
                Kind = WireMessageKind.Request, CorrelationId = checked(id + 2),
                Request = _insert!.Reservation, TimeoutMilliseconds = _operationTimeoutMilliseconds
            } : null;
            using var frame = outgoing is null ? null : follow is null
                ? TransportFrameCodec.RentFrame(outgoing, Limits, requestValidated: true)
                : TransportFrameCodec.RentRequestWithControl(outgoing, follow, Limits, third);
            deadlineToken.ThrowIfCancellationRequested();
            WireMessage reply;
            try
            {
                sent = true;
                _correlationId = id;
                _attachedRead = null;
                if (release) _releaseStartedAt = Environment.TickCount64;
                if (frame is not null)
                {
                    await TransportFrameCodec.WriteFramesAsync(_stream, frame.Memory, WireMessageKind.Request,
                        prepare ? 3 : follow is null ? 1 : 2, deadlineToken).ConfigureAwait(false);
                }
                reply = ValidateReply(await ReadReplyAsync(_stream, Limits, Limits.MaximumFrameBytes, deadlineToken,
                    (int)request.Command, attached is null).ConfigureAwait(false), id, request, CommitCursors, Limits);

                if (prepare)
                    await ReadInsertControlsAsync(_insert!, reply, deadlineToken).ConfigureAwait(false);
                else if (reserve)
                {
                    if (reply.Error is RemoteErrorCode.None or RemoteErrorCode.LimitExceeded)
                    {
                        // The host allows split retries under this same lease. Drain the
                        // extra reply before any retry and never request the grant twice.
                        var second = await ReadReplyAsync(_stream, Limits, Math.Min(1024, Limits.MaximumFrameBytes),
                            deadlineToken, (int)EncodedStoreCommand.ReserveRevisions, dependent: false).ConfigureAwait(false);
                        Pipeline!.Remember(ValidateReply(second, ++_correlationId, UpdatePipeline.SingleRevision, false, Limits));
                    }
                    else BreakConnection(); // Keep the first denial and discard unread data.
                }
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException or ObjectDisposedException)
            {
                BreakConnection();
                if (request.IsMutation) throw new RemoteCommitOutcomeUnknownException(ex);
                throw;
            }

            if (reply.Error is RemoteErrorCode.OutcomeUnknown or RemoteErrorCode.ProtocolError or RemoteErrorCode.DeadlineExceeded
                or RemoteErrorCode.AuthenticationExpired or RemoteErrorCode.AuthenticationRequired)
                BreakConnection();
            ThrowRemoteError(reply.Error);
            _releaseSent = release || attached is not null && RepositoryLeaseProtocol.IsTerminal(request, reply.Response!);
            // Attached command bytes are part of the admission frame.
            telemetry.Complete(frame?.Memory.Length ?? 0);
            return reply.Response!;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (sent && request.IsMutation) throw new RemoteCommitOutcomeUnknownException(ex);
            throw new TimeoutException("The remote store operation timed out.", ex);
        }
        finally
        {
            if (usingReusableDeadline && _reusableDeadline is { IsCancellationRequested: false } reusable)
                reusable.CancelAfter(Timeout.InfiniteTimeSpan);
            ownedDeadline?.Dispose();
            if (acquired) _requestGate.Release();
        }
        }
        catch (Exception exception) { TransportTelemetry.Fail(telemetry, exception); throw; }
    }

    /// <summary>Detach a drained transport only after a matching server release. Release is
    /// housekeeping. Its failure must never change a confirmed storage outcome.</summary>
    async ValueTask ITcpRepositoryLease.CompleteAsync(CancellationToken token)
    {
        if (_onReleased is not { } park || token.IsCancellationRequested || Volatile.Read(ref _broken) != 0
            || !_requestGate.Wait(0)) return;
        var release = DatabaseTelemetryScope.Start(_telemetry, DatabaseComponent.TcpClient, DatabaseOperation.Disconnect)
            .WithConnection(DiagnosticConnectionId);
        try
        {
            if (_attachedRead is not null || Pipeline?.HasUnclaimedReservation == true || _insert?.HasUnclaimedReservation == true
                || Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _broken) != 0 || !_transport.CanReuse) return;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(Math.Min(1000, _operationTimeoutMilliseconds));
            var id = checked(_correlationId + 1);
            if (!_releaseSent)
                await TransportFrameCodec.WriteAsync(_stream, RepositoryLeaseProtocol.Release(id), Limits, deadline.Token).ConfigureAwait(false);
            var reply = await ReadReplyAsync(_stream, Limits, Math.Min(1024, Limits.MaximumFrameBytes),
                deadline.Token, TcpPhaseTrace.Release, dependent: !_releaseSent).ConfigureAwait(false);
            if (reply == RepositoryLeaseProtocol.Released(id, 0)) return;
            if (!RepositoryLeaseProtocol.TryReadRelease(reply, id, out var idle))
                throw new RemoteStoreException(RemoteErrorCode.ProtocolError, "Invalid repository lease release.");
            // The host may already have waited while the client validated the result.
            // Charge the whole interval since sending as a conservative upper bound.
            if (_releaseSent)
            {
                idle -= TimeSpan.FromMilliseconds(Environment.TickCount64 - _releaseStartedAt);
                if (idle <= TimeSpan.Zero) return;
            }
            if (deadline.IsCancellationRequested || Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _onReleased = null;
            _reusableDeadline?.Dispose();
            park(_transport, idle);
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException or ObjectDisposedException)
        {
            TransportTelemetry.Fail(release, ex);
            release = default;
            BreakConnection();
        }
        finally { _requestGate.Release(); release.Complete(); }
    }

    private static void ThrowRemoteError(RemoteErrorCode code)
    {
        if (code == RemoteErrorCode.None) return;
        if (code == RemoteErrorCode.OutcomeUnknown) throw new RemoteCommitOutcomeUnknownException();
        throw new RemoteStoreException(code, $"The remote store rejected the operation ({code}).");
    }

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _broken) != 0)
            throw new IOException("The remote session has failed. Open a new connection and reconcile any uncertain mutation.");
    }

    private void BreakConnection()
    {
        Interlocked.Exchange(ref _broken, 1);
        _transport.Abort();
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _onReleased = null;
            _transport.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}
