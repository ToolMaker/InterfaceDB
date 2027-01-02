// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Networking.Tcp.Protocol;

/// <summary>Host-configured compatibility identity. Values are compared ordinally, not trusted as attestation.</summary>
public sealed record CompatibilityManifest
{
    public required string ApiVersion { get; init; }
    public required string StorageEngine { get; init; }
    public required string StorageFormat { get; init; }
    public required string EnvelopeFormat { get; init; }
    public required string ContractIdentity { get; init; }
    public required string ContractVersion { get; init; }
    public required string ContractSchemaHash { get; init; }
    public required string ImplementationManifestHash { get; init; }
    public required string IndexDefinitionHash { get; init; }
    public string? ApprovedBuildIdentity { get; init; }

    internal void Validate()
    {
        TransportValidation.ControlString(ApiVersion, false);
        TransportValidation.ControlString(StorageEngine, false);
        TransportValidation.ControlString(StorageFormat, false);
        TransportValidation.ControlString(EnvelopeFormat, false);
        TransportValidation.ControlString(ContractIdentity, false);
        TransportValidation.ControlString(ContractVersion, false);
        TransportValidation.ControlString(ContractSchemaHash, false);
        TransportValidation.ControlString(ImplementationManifestHash, false);
        TransportValidation.ControlString(IndexDefinitionHash, false);
        TransportValidation.ControlString(ApprovedBuildIdentity, true);
    }
}

public sealed record TransportLimits
{
    public int MaximumFrameBytes { get; init; } = 8 * 1024 * 1024;
    public int MaximumPayloadBytes { get; init; } = 4 * 1024 * 1024;
    public int MaximumKeyBytes { get; init; } = 1024;
    public int MaximumBatchItems { get; init; } = 64;
    public int MaximumPageItems { get; init; } = 128;

    public void Validate()
    {
        if (MaximumFrameBytes is < 16 * 1024 or > 64 * 1024 * 1024
            || MaximumPayloadBytes < 1 || MaximumPayloadBytes > MaximumFrameBytes / 2
            || MaximumKeyBytes is < 1 or > 4096 || MaximumBatchItems is < 1 or > 1024
            || MaximumPageItems is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(TransportLimits), "Invalid transport resource limits.");
    }

    internal TransportLimits Intersect(TransportLimits other) => new()
    {
        MaximumFrameBytes = Math.Min(MaximumFrameBytes, other.MaximumFrameBytes),
        MaximumPayloadBytes = Math.Min(MaximumPayloadBytes, other.MaximumPayloadBytes),
        MaximumKeyBytes = Math.Min(MaximumKeyBytes, other.MaximumKeyBytes),
        MaximumBatchItems = Math.Min(MaximumBatchItems, other.MaximumBatchItems),
        MaximumPageItems = Math.Min(MaximumPageItems, other.MaximumPageItems)
    };
}

public enum RemoteErrorCode
{
    None, InvalidRequest, IncompatibleManifest, Unauthorized, UnknownStore, Busy,
    UnsupportedCapability, LimitExceeded, StorageFailure, OutcomeUnknown, DeadlineExceeded, ProtocolError,
    AuthenticationRequired, AuthenticationExpired, RevisionConflict, AccountChanged
}

public enum TcpStoreAuthenticationMode { MutualTls, JwtBearer, MutualTlsAndJwtBearer, Provider }

public class RemoteStoreException : IOException
{
    public RemoteStoreException(RemoteErrorCode code, string message, Exception? innerException = null)
        : base(message, innerException) => Code = code;
    public RemoteErrorCode Code { get; }
}

/// <summary>A mutation may have committed. Reconcile with storage before deciding to retry.</summary>
public sealed class RemoteCommitOutcomeUnknownException : RemoteStoreException
{
    public RemoteCommitOutcomeUnknownException(Exception? innerException = null)
        : base(RemoteErrorCode.OutcomeUnknown, "The remote mutation may have committed; its acknowledgement was not received. Reconcile before retrying.", innerException) { }
}

/// <summary>Public compatibility and opaque data boundary approved by the server.</summary>
public sealed record TcpStoreDescriptor(CompatibilityManifest Manifest, string ScopeIdentity)
{
    public AccountIdentity? AccountIdentity { get; init; }
}

public sealed record TcpStoreClientOptions
{
    // Assertion only. Only trusted registrations on the server select the policy.
    internal string? RequiredStorageAccess { get; init; }
    internal bool NegotiateServerSearch { get; init; }
    internal bool NegotiateCommittedRead { get; init; }
    internal bool NegotiateKeyedReads { get; init; }
    internal bool NegotiateNextInlinePoint { get; init; }
    internal bool NegotiateCommitCursors { get; init; }
    internal bool NegotiateConcurrentUpdates { get; init; }
    internal Func<string?>? PrepareUpdateKey { get; init; }
    internal Func<TransportLimits, RepositoryFeatures, EncodedStoreRequest?>? PrepareInlineRead { get; init; }
    public InterfaceDB.Engine.Diagnostics.IDatabaseTelemetry? Telemetry { get; init; }
    /// <summary>Let one typed repository keep one idle TLS connection. Every new lease
    /// still authenticates and authorizes. Direct sessions and subscriptions are independent.</summary>
    public bool ReuseRepositoryConnections { get; init; } = true;
    /// <summary>Opt in to one Provider login per private TLS connection. Each new lease
    /// revalidates the account and grants. Dispose the repository on logout. If the host
    /// does not opt in, credentials are still supplied for every lease.</summary>
    public bool UseConnectionLogin { get; init; }
    /// <summary>Opt in to using the typed repository's first Provider login for both scope
    /// discovery and the first data lease. Requires UseConnectionLogin. Discovery grants no
    /// access to records. Both admissions check the account, policy and scope independently.
    /// Hosts without this protocol continue to use two connections.</summary>
    public bool UseDiscoveryLogin { get; init; }
    /// <summary>Opt in to attaching a read-only request to a renewed connection login.
    /// Requires UseConnectionLogin and a compatible host. An attached request is never retried
    /// on socket failure. The next caller can open a fresh connection.</summary>
    public bool UseInlineReads { get; init; }
    /// <summary>Optional routing for new connections and new repository leases. The configured Host remains the logical destination.</summary>
    public TcpRouteBinding? Routing { get; init; }
    internal (string Host, int Port) ResolveEndpoint() => Routing?.Resolve(Host, Port) ?? (Host, Port);
    public required string Host { get; init; }
    public required int Port { get; init; }
    public required string StoreAlias { get; init; }
    /// <summary>Untrusted group/account selector, authorized by the server policy.</summary>
    public string? RequestedScope { get; init; }
    /// <summary>Optional opaque scope identity from a previous server approval; mismatch rejects the connection.</summary>
    public string? ExpectedScopeIdentity { get; init; }
    public required CompatibilityManifest Manifest { get; init; }
    public X509Certificate2? ClientCertificate { get; init; }
    public TcpStoreAuthenticationMode AuthenticationMode { get; init; } = TcpStoreAuthenticationMode.MutualTls;
    /// <summary>Obtains a caller-supplied or identity-provider-issued token before connecting. Never replays storage operations.</summary>
    public IAccessTokenProvider? TokenProvider { get; init; }
    /// <summary>Credentials for Provider mode. Sent only after TLS server authentication.</summary>
    public IClientCredentialsProvider? CredentialsProvider { get; init; }
    /// <summary>Optional stable account binding. A different server-authenticated account is rejected.</summary>
    public AccountIdentity? ExpectedAccountIdentity { get; init; }
    /// <summary>Optional application login guard for provider-mode managed caches and
    /// connection login. Return null at sign-out and dispose the account's repository.</summary>
    public IClientAccountSession? AccountSession { get; init; }
    /// <summary>Must match the server's acknowledgement contract. Early acknowledgement requires
    /// AfterWriteCommits in place of DurableCommits on each side, including discovery.</summary>
    public EncodedStoreCapabilities RequiredCapabilities { get; init; } = EncodedStoreCapabilities.All;
    public TransportLimits Limits { get; init; } = new();
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Defaults to Host. Set when connecting by IP to a certificate with a DNS name.</summary>
    public string? TargetHost { get; init; }
    /// <summary>Optional explicit trust policy, e.g. private CA validation. Null uses platform chain/hostname validation.</summary>
    public RemoteCertificateValidationCallback? ServerCertificateValidation { get; init; }
}

/// <summary>The host borrows the store; stop the host before disposing the store.</summary>
public sealed record TcpStoreRegistration(string Alias, CompatibilityManifest Manifest, IEncodedEnvelopeStore Store)
{
    /// <summary>Maximum distinct existing-key updates per durable commit, from 1 to 16.
    /// Default 1 serializes writers. Grouping requires a shared exact journal and connection login.
    /// Also bounds inline read rounds for leases without a committed view. Committed
    /// readers use the provider's read limits independently of the update width.</summary>
    public int MaximumConcurrentUpdates { get; init; } = 1;

    internal ITcpRecordEndpoint? RecordEndpoint { get; init; }
    internal ITcpSearchRegistration? Search { get; init; }
    internal StorageAccessPolicy? DeclaredAccess { get; private init; }

    /// <summary>Automatically binds the access declaration from the trusted server-side interface.</summary>
    public static TcpStoreRegistration ForContract<TContract>(string alias, CompatibilityManifest manifest,
        IEncodedEnvelopeStore store) where TContract : class =>
        new TcpStoreRegistration(alias, manifest, store).WithContract<TContract>();

    /// <summary>Attach a typed access declaration to a registration, including a versioned store.</summary>
    public TcpStoreRegistration WithContract<TContract>() where TContract : class
    {
        var policy = StorageAccessPolicy.For<TContract>();
        if (AccessPolicy is not null) StorageAccessPolicy.ValidateBinding(policy, AccessPolicy);
        return this with { AccessPolicy = policy, DeclaredAccess = policy };
    }

    /// <summary>Server-owned policy; null inherits DefaultAccessPolicy. Use UnrestrictedDataAccessPolicy to explicitly opt out.</summary>
    public IDataAccessPolicy? AccessPolicy { get; init; }
    /// <summary>Opt in to authorized schema discovery for this alias by supplying a descriptor provider.</summary>
    public IContractDescriptorProvider? ContractDescriptorProvider { get; init; }
    /// <summary>Explicit authority to import external revisions; null denies remote imports. Normal saves are unaffected.</summary>
    public IRepositoryRevisionImportPolicy? RevisionImportPolicy { get; init; }
}

public sealed record TcpStoreHostOptions
{
    public InterfaceDB.Engine.Diagnostics.IDatabaseTelemetry? Telemetry { get; init; }
    public IPEndPoint ListenEndPoint { get; init; } = new(IPAddress.Loopback, 7443);
    public required X509Certificate2 ServerCertificate { get; init; }
    public required IReadOnlyList<TcpStoreRegistration> Stores { get; init; }

    /// <summary>Optional dedicated 32-byte signing secret for protected record identities.
    /// Read once at host startup. Use the same secret on restarts of the same logical database
    /// to preserve outstanding edits. Otherwise each host generates a private random secret.
    /// Never reuse a storage, TLS or authentication key.</summary>
    public IKeyProvider? RecordIdentitySigningKey { get; init; }
    /// <summary>Required authorization of the authenticated client certificate for the selected alias.</summary>
    public Func<X509Certificate2, string, bool>? AuthorizeClient { get; init; }
    public TcpStoreAuthenticationMode AuthenticationMode { get; init; } = TcpStoreAuthenticationMode.MutualTls;
    public IAccessTokenValidator? TokenValidator { get; init; }
    public IAuthenticationProvider? AuthenticationProvider { get; init; }
    /// <summary>Allow a compatible provider to revalidate its original login on the
    /// same TLS connection. Requires client opt-in. Does not apply to JWT.</summary>
    public bool AllowConnectionLogin { get; init; }
    /// <summary>Optional wait for a busy data scope on an authenticated inline read.
    /// Zero preserves immediate Busy. Positive values require connection login, are
    /// capped at one second and must fit inside the admission and operation budgets.</summary>
    public TimeSpan MaximumInlineReadWait { get; init; }
    /// <summary>Optional admission wait for a renewed repository lease with no attached
    /// command on an already authenticated connection. Inline reads have their own
    /// limit. Zero preserves immediate Busy. Maximum one second.</summary>
    public TimeSpan MaximumRepositoryLeaseWait { get; init; }
    /// <summary>Optional dedicated registration endpoint in Provider mode. Never exposes the credential repository.</summary>
    public IDatabaseAccountManager? AccountManager { get; init; }
    /// <summary>Required in JWT/Provider modes: authorize the validated identity for this alias and requested capabilities.</summary>
    public Func<AuthenticatedIdentity, string, EncodedStoreCapabilities, bool>? AuthorizeIdentity { get; init; }
    /// <summary>Optional default data policy. Null leaves authenticated data unpartitioned; authentication still applies.</summary>
    public IDataAccessPolicy? DefaultAccessPolicy { get; init; }
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    /// <summary>Optional explicit client trust policy. Null uses platform chain validation.</summary>
    public RemoteCertificateValidationCallback? ClientCertificateValidation { get; init; }
    public TransportLimits Limits { get; init; } = new();
    public int MaximumConnections { get; init; } = 16;
    /// <summary>Maximum long-lived listeners. Null reserves half the connection budget for subscriptions.</summary>
    public int? MaximumSubscriptions { get; init; }
    /// <summary>Maximum idle repository connections, within MaximumConnections. Null uses the
    /// remaining capacity after reserving the subscription budget and one new operation. Zero disables reuse.</summary>
    public int? MaximumIdleConnections { get; init; }
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>Maximum lifetime for admitting operations to a storage session. Activity cannot extend it.</summary>
    public TimeSpan MaximumSessionLifetime { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan MaximumOperationTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Optional local diagnostics. Exceptions and paths are never sent to the remote client.</summary>
    public Action<Exception>? OnError { get; init; }
}

internal static partial class TransportValidation
{
    internal static void ConfigureSubscriptionKeepAlive(System.Net.Sockets.Socket socket)
    {
        // Detect a silently broken idle connection without querying repository state.
        socket.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Tcp, System.Net.Sockets.SocketOptionName.TcpKeepAliveTime, 30);
        socket.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Tcp, System.Net.Sockets.SocketOptionName.TcpKeepAliveInterval, 10);
        socket.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Tcp, System.Net.Sockets.SocketOptionName.TcpKeepAliveRetryCount, 3);
    }

    internal const int MaximumHelloFrameBytes = 64 * 1024;
    internal const int MaximumAccessTokenBytes = 16 * 1024;
    internal const int MaximumControlStringBytes = 1024;
    internal static bool RequiresCertificate(TcpStoreAuthenticationMode mode) => mode is TcpStoreAuthenticationMode.MutualTls or TcpStoreAuthenticationMode.MutualTlsAndJwtBearer;
    internal static bool RequiresToken(TcpStoreAuthenticationMode mode) => mode is TcpStoreAuthenticationMode.JwtBearer or TcpStoreAuthenticationMode.MutualTlsAndJwtBearer;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static void ControlString(string? value, bool nullable)
    {
        if (value is null && nullable) return;
        if (string.IsNullOrWhiteSpace(value) || StrictUtf8.GetByteCount(value) > MaximumControlStringBytes)
            throw new ArgumentException("A required compatibility value is missing or too long.");
    }

    internal static void Alias(string alias)
    {
        if (string.IsNullOrEmpty(alias) || alias.Length > 128)
            throw new ArgumentException("Store aliases must contain 1-128 ASCII letters, digits, hyphens or underscores.", nameof(alias));
        for (int i = 0; i < alias.Length; i++)
        {
            char c = alias[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new ArgumentException("Store aliases must contain 1-128 ASCII letters, digits, hyphens or underscores.", nameof(alias));
        }
    }

    internal static void Duration(TimeSpan value, string name)
    {
        if (value < TimeSpan.FromMilliseconds(1) || value > TimeSpan.FromMinutes(10))
            throw new ArgumentOutOfRangeException(name);
    }

    internal const EncodedStoreCapabilities KnownCapabilities =
        EncodedStoreCapabilities.All | EncodedStoreCapabilities.AfterWriteCommits;

    internal static EncodedStoreCapabilities CommitCapability(EncodedStoreCapabilities capabilities)
    {
        var mode = capabilities & (EncodedStoreCapabilities.DurableCommits | EncodedStoreCapabilities.AfterWriteCommits);
        if ((capabilities & ~KnownCapabilities) != 0
            || mode is not (EncodedStoreCapabilities.DurableCommits or EncodedStoreCapabilities.AfterWriteCommits))
            throw new ArgumentException("Known capabilities and exactly one commit acknowledgement mode are required.");
        return mode;
    }

    internal static void Capabilities(EncodedStoreCapabilities capabilities) => _ = CommitCapability(capabilities);


    internal const int FrameOverheadReserve = 2048;
    internal const int RecordOverheadReserve = 32;

    internal static void CheckBatchBudget(ReadOnlySpan<EncodedMutation> mutations, TransportLimits limits)
        => MeasureBatch(mutations).Check(limits);

    // The mutation bytes are common to all members of a group commit. The key
    // reserve, item count limit and frame limit belong to each connection.
    internal readonly record struct BatchSize(int Count, long Bytes)
    {
        internal void Check(TransportLimits limits)
        {
            if (Count > limits.MaximumBatchItems || Bytes + limits.MaximumKeyBytes > limits.MaximumFrameBytes)
                throw new EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded,
                    "The atomic batch exceeds the configured capacity.");
        }
    }

    internal static BatchSize MeasureBatch(ReadOnlySpan<EncodedMutation> mutations)
    {
        long bytes = FrameOverheadReserve;
        foreach (var mutation in mutations)
            bytes += RecordOverheadReserve + StrictUtf8.GetByteCount(mutation.Key) + (mutation.Payload?.Length ?? 0)
                + (mutation.IdentityProof is null ? 0 : mutation.IdentityProof.Length + 2);
        return new(mutations.Length, bytes);
    }

    // An ineligible hint must leave the original operation in control of validation.
    internal static bool FitsKeyHint(string key, TransportLimits limits)
    {
        if (key.Length > limits.MaximumKeyBytes || string.IsNullOrWhiteSpace(key)) return false;
        try { return StrictUtf8.GetByteCount(key) <= limits.MaximumKeyBytes; }
        catch (EncoderFallbackException) { return false; }
    }

    internal static void Request(EncodedStoreRequest request, TransportLimits limits, bool skipUtf8LengthCheck = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Command)) throw new ArgumentException("Unknown storage command.");
        void Key(string? key)
        {
            if (string.IsNullOrWhiteSpace(key) || (!skipUtf8LengthCheck && StrictUtf8.GetByteCount(key) > limits.MaximumKeyBytes))
                throw new ArgumentException("A storage key is missing or too long.");
        }
        void Payload(byte[]? payload)
        {
            if (payload is null || (!skipUtf8LengthCheck && payload.Length > limits.MaximumPayloadBytes))
                throw new ArgumentException("A payload is missing or exceeds the configured limit.");
        }
        // Reject irrelevant fields too: there is one canonical shape for each operation.
        if ((request.Command is not (EncodedStoreCommand.Get or EncodedStoreCommand.Put or EncodedStoreCommand.Delete) && request.Key is not null)
            || (request.Command is not (EncodedStoreCommand.Put or EncodedStoreCommand.ReserveRevisions or EncodedStoreCommand.Search)
                && !request.IsRecordCommit && request.Payload is not null)
            || (request.Command != EncodedStoreCommand.GetMany && request.Keys is not null)
            || (request.Command != EncodedStoreCommand.ApplyBatch && !request.IsRecordCommit && request.Mutations is not null)
            || (request.Command is not (EncodedStoreCommand.Enumerate or EncodedStoreCommand.Changes or EncodedStoreCommand.Search) && request.AfterKey is not null)
            || (request.Command is not (EncodedStoreCommand.Enumerate or EncodedStoreCommand.Changes or EncodedStoreCommand.ReserveRevisions or EncodedStoreCommand.Search) && request.PageSize != 0))
            throw new ArgumentException("Unexpected storage command fields.");
        switch (request.Command)
        {
            case EncodedStoreCommand.ReserveRevisions:
                if (request.PageSize < 1 || request.PageSize > limits.MaximumBatchItems
                    || (request.Payload is not null && (request.Payload.Length != 8
                        || System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(request.Payload) <= 0)))
                    throw new ArgumentException("Invalid revision reservation.");
                break;
            case EncodedStoreCommand.Get:
            case EncodedStoreCommand.Delete: Key(request.Key); break;
            case EncodedStoreCommand.Put: Key(request.Key); Payload(request.Payload); break;
            case EncodedStoreCommand.GetMany:
                if (request.Keys is null || request.Keys.Length < 1 || request.Keys.Length > limits.MaximumBatchItems)
                    throw new ArgumentException("Invalid key batch size.");
                for (int i = 0; i < request.Keys.Length; i++) Key(request.Keys[i]);
                break;
            case EncodedStoreCommand.ApplyBatch:
            case EncodedStoreCommand.CommitRecords:
            case EncodedStoreCommand.CommitTombstones:
                if (request.IsRecordCommit && request.Payload is { } budget && (budget.Length != sizeof(long)
                    || System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(budget) < 0))
                    throw new ArgumentException("Invalid record response budget.");
                if (request.Mutations is null || request.Mutations.Length < 1 || request.Mutations.Length > limits.MaximumBatchItems)
                    throw new ArgumentException("Invalid mutation batch size.");
                var mutations = request.Mutations;
                HashSet<string>? unique = mutations.Length > 2 ? new(mutations.Length, StringComparer.Ordinal) : null;
                for (int i = 0; i < mutations.Length; i++)
                {
                    var mutation = mutations[i];
                    ArgumentNullException.ThrowIfNull(mutation);
                    if (request.Command == EncodedStoreCommand.CommitTombstones && mutation.Payload is null)
                        throw new ArgumentException("A synchronized delete requires its operation ID.");
                    if (request.IsRecordCommit
                        ? mutation.ExpectedRevision is null or < 0 || (mutation.Payload is null && mutation.ExpectedRevision == 0)
                        : mutation.ExpectedRevision is not null || mutation.IdentityProof is not null)
                        throw new ArgumentException("Invalid revision precondition for this command.");
                    if (request.IsRecordCommit && (mutation.ExpectedRevision == 0
                        ? mutation.IdentityProof is not null
                        : mutation.IdentityProof is not { Length: TcpRecordProofs.Size }))
                        throw new ArgumentException("Invalid identity proof for this revision.");
                    Key(mutation.Key);
                    if (unique is not null)
                    {
                        if (!unique.Add(mutation.Key)) throw new ArgumentException("Duplicate mutation keys are not allowed.");
                    }
                    else if (i == 1 && string.Equals(mutations[0].Key, mutation.Key, StringComparison.Ordinal))
                    {
                        throw new ArgumentException("Duplicate mutation keys are not allowed.");
                    }
                    if (mutation.Payload is not null) Payload(mutation.Payload);
                }
                break;
            case EncodedStoreCommand.Search:
                if (request.AfterKey is null)
                {
                    Payload(request.Payload);
                    if (request.Payload!.Length is 0 or > TcpSearchProtocol.MaximumBytes)
                        throw new ArgumentException("Invalid search size.");
                }
                else if (request.Payload is not null)
                    throw new ArgumentException("A continuation cannot replace a search.");
                goto case EncodedStoreCommand.Enumerate;
            case EncodedStoreCommand.Changes:
            case EncodedStoreCommand.Enumerate:
                if (request.AfterKey is not null) Key(request.AfterKey);
                if (request.PageSize < 1 || request.PageSize > limits.MaximumPageItems)
                    throw new ArgumentException("Invalid page size.");
                break;
        }
    }
}

internal enum WireMessageKind
{
    Hello = 1, HelloResult, Request, Response, Close, Subscribe, Changed, Discover, CreateAccount,
    AccountResult, DescribeContract = 11, RecordHello, ReleaseLease, LeaseReleased
}

internal sealed record WireMessage
{
    public RepositoryFeatures Features { get; init; }
    public string? UpdateKey { get; init; }
    public long? UpdateHeadroom { get; init; }
    public string? StorageAccessId { get; init; }
    public required WireMessageKind Kind { get; init; }
    public long CorrelationId { get; init; }
    public string? StoreAlias { get; init; }
    public CompatibilityManifest? Manifest { get; init; }
    public TransportLimits? Limits { get; init; }
    public EncodedStoreCapabilities Capabilities { get; init; }
    public EncodedStoreRequest? Request { get; init; }
    public EncodedStoreResponse? Response { get; init; }
    public RemoteErrorCode Error { get; init; }
    public int TimeoutMilliseconds { get; init; }
    public string? AccessToken { get; init; }
    public TcpStoreAuthenticationMode AuthenticationMode { get; init; }
    public string? RequestedScope { get; init; }
    public string? ScopeIdentity { get; init; }
    public override string ToString() => $"WireMessage {{ Kind = {Kind}, CorrelationId = {CorrelationId} }}";
}
