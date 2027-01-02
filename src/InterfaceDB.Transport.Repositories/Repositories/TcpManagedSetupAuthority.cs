// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text.Json;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Networking.Tcp.Managed;

/// <summary>Fetches one authorized setup before opening storage. Owns reconnect discovery; never downloads code or server configuration.</summary>
public sealed class TcpManagedSetupAuthority : IRepositoryVersionAuthority, IManagedRepositorySettings
{
    private readonly TcpStoreClientOptions _connection;
    private readonly string _name, _contract;
    private readonly string? _requestedProvider;
    private readonly IManagedSetupVerifier _verifier;
    private readonly IManagedSetupReceiptStore _receipts;
    private readonly TimeProvider _clock;
    private readonly BoundTokenProvider? _tokens;
    private AccountIdentity? _account;
    private IDeclaredStorageAccess? _declaration;
    private string? ActorPartition => (_tokens?.Identity ?? Volatile.Read(ref _account)) is { } account
        ? DataAccessScope.Partitioned(account.Authority, account.Subject).Identity : null;
    internal bool UsesProvider => _tokens is null;
    internal void RequireAccess(IDeclaredStorageAccess declaration)
    {
        if (Interlocked.CompareExchange(ref _declaration, declaration, null) is { } prior && prior != declaration)
            throw new InvalidOperationException("An approval authority belongs to a single access declaration.");
        if (Volatile.Read(ref _grant) is { } grant) CheckDeclaration(grant);
    }

    internal string? ApprovedCacheKey(string label) => Volatile.Read(ref _grant) is { } grant
        ? ManagedSetupProtocol.Hash(JsonSerializer.Serialize(new[] { "managed-cache-v2", grant.Audience,
            _contract, _name, _connection.RequestedScope, label, grant.SubjectPartition, grant.DataScopeIdentity,
            grant.StorageAccessId, grant.Setup.RemoteAlias })) : null;
    private ManagedClientSetupGrant? _grant;
    public string Scope { get; }
    public CompatibilityManifest? LastApprovedManifest => Volatile.Read(ref _grant)?.Setup.Manifest;
    public ManagedClientSetup Setup => Volatile.Read(ref _grant)?.Setup ?? throw new InvalidOperationException("The server has not approved a client setup.");
    public string LocalProviderId => Setup.LocalProviderId;
    public RepositoryReadPreference ReadPreference => Setup.ReadPreference;
    public string SelectionIdentity => ManagedSetupProtocol.Hash(JsonSerializer.Serialize(Setup));
    public static string Audience(TcpStoreClientOptions connection) => JsonSerializer.Serialize(new[]
        { connection.Host.ToLowerInvariant(), connection.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), (connection.TargetHost ?? connection.Host).ToLowerInvariant() });

    public TcpManagedSetupAuthority(TcpStoreClientOptions connection, string setupName, string contractIdentity,
        IManagedSetupVerifier verifier, IManagedSetupReceiptStore receipts, string? requestedProvider = null, TimeProvider? clock = null)
    {
        if (!(connection.AuthenticationMode == TcpStoreAuthenticationMode.JwtBearer && connection.TokenProvider is not null
            || connection.AuthenticationMode == TcpStoreAuthenticationMode.Provider && connection.CredentialsProvider is not null))
            throw new ArgumentException("Managed setup negotiation requires a JWT or provider login over TLS.", nameof(connection));
        TransportValidation.ControlString(contractIdentity, false);
        if (requestedProvider is not null) TransportValidation.Alias(requestedProvider);
        _name = setupName; _contract = contractIdentity; _requestedProvider = requestedProvider;
        _verifier = verifier; _receipts = receipts; _clock = clock ?? TimeProvider.System;
        _tokens = connection.AuthenticationMode == TcpStoreAuthenticationMode.JwtBearer ? new(connection.TokenProvider!, managedSetup: true) : null;
        if (_tokens is null && connection.TokenProvider is not null)
            throw new ArgumentException("Provider login cannot be combined with JWT login.", nameof(connection));
        _connection = connection with
        {
            TokenProvider = _tokens, Manifest = ManagedSetupProtocol.Manifest, StoreAlias = ManagedSetupProtocol.Alias(contractIdentity, setupName),
            ExpectedScopeIdentity = null,
            RequiredCapabilities = EncodedStoreCapabilities.Read | EncodedStoreCapabilities.DurableCommits
        };
        Scope = Audience(connection) + "|" + setupName + "|" + contractIdentity + "|" + JsonSerializer.Serialize(connection.RequestedScope);
    }

    public TcpStoreClientOptions DataConnection(CompatibilityManifest manifest)
    {
        var grant = Volatile.Read(ref _grant) ?? throw new InvalidOperationException("No approved setup.");
        return BoundConnection() with
        {
            StoreAlias = grant.Setup.RemoteAlias, Manifest = manifest,
            RequestedScope = grant.Setup.DataScope ?? _connection.RequestedScope,
            ExpectedScopeIdentity = grant.DataScopeIdentity, RequiredStorageAccess = grant.StorageAccessId,
            RequiredCapabilities = EncodedStoreCapabilities.All
        };
    }

    private TcpStoreClientOptions BoundConnection() => _connection with
    { ExpectedAccountIdentity = Volatile.Read(ref _account) ?? _connection.ExpectedAccountIdentity };

    private (IManagedSetupReceiptStore Store, string Key) Receipt()
    {
        var actor = ActorPartition ?? throw new UnauthorizedAccessException("An online login is required.");
        if (_declaration is null && !UsesProvider) return (_receipts, ManagedSetupProtocol.Hash(Scope + "|" + actor));
        var key = ManagedSetupProtocol.Hash(JsonSerializer.Serialize(new[]
            { "account-approval-v1", Audience(_connection), _contract, _name, _connection.RequestedScope, actor }));
        return (_receipts.ForAccount(key), key);
    }

    public async ValueTask<CompatibilityManifest> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        if (_tokens is not null) await _tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var bytes = await ReadSignedSetupAsync(cancellationToken).ConfigureAwait(false);
            var grant = Validate(bytes);
            var (receipts, receiptKey) = Receipt();
            // Provider/dataset changes need an explicit cache migration, never an empty replacement that loses pending writes.
            var previous = Volatile.Read(ref _grant);
            if (previous is null && await receipts.ReadAsync(receiptKey, cancellationToken).ConfigureAwait(false) is { } cached)
                previous = Decode(cached, requireUnexpired: false);
            if (previous is not null && (previous.Setup.LocalProviderId != grant.Setup.LocalProviderId || previous.Setup.RemoteAlias != grant.Setup.RemoteAlias
                || previous.Setup.DataScope != grant.Setup.DataScope || previous.DataScopeIdentity != grant.DataScopeIdentity
                || previous.StorageAccessId != grant.StorageAccessId))
                throw new InvalidOperationException("Changing a setup's provider, dataset or data scope requires an explicit cache migration or a new setup name.");
            await receipts.WriteAsync(receiptKey, Convert.ToBase64String(bytes), cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _grant, grant);
            return grant.Setup.Manifest;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (TcpRepositoryAvailability.IsUnavailable(exception))
        {
            // A stored account name or expected ID is never proof of a fresh provider login.
            if (UsesProvider && Volatile.Read(ref _grant) is null) throw;
            var (receipts, receiptKey) = Receipt();
            if (Volatile.Read(ref _grant) is null && await receipts.ReadAsync(receiptKey, cancellationToken).ConfigureAwait(false) is { } cached)
                Volatile.Write(ref _grant, Decode(cached));
            // The coordinator handles downtime and its last committed version receipt. First-use offline startup still fails.
            if (Volatile.Read(ref _grant) is not null) await ValidateAccessAsync(false, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask<byte[]> ReadSignedSetupAsync(CancellationToken cancellationToken)
    {
        await using var connection = await TcpEncodedEnvelopeStore.ConnectAsync(BoundConnection(), cancellationToken).ConfigureAwait(false);
        if (UsesProvider)
        {
            var current = connection.AccountIdentity ?? throw new UnauthorizedAccessException("Missing account receipt.");
            if (Interlocked.CompareExchange(ref _account, current, null) is { } prior && current != prior)
                throw new UnauthorizedAccessException("Reopen the managed repository for the new login.");
        }
        return await connection.GetAsync(ManagedSetupProtocol.RequestKey(_contract, _requestedProvider), cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("The server did not return an approved client setup.");
    }

    private ManagedClientSetupGrant Decode(string encoded, bool requireUnexpired = true)
    {
        try
        {
            if (encoded.Length > ManagedSetupProtocol.MaximumReceiptBytes * 2) throw new FormatException();
            return Validate(Convert.FromBase64String(encoded), requireUnexpired);
        }
        catch (FormatException) { throw new InvalidDataException("The cached setup approval is invalid."); }
    }
    private ManagedClientSetupGrant Validate(byte[] receipt, bool requireUnexpired = true)
    {
        var grant = ManagedSetupProtocol.Verify(receipt, _verifier);
        if (grant.Setup is null || grant.Setup.Manifest is null) throw new InvalidDataException("Invalid setup approval.");
        ManagedSetupProtocol.Validate(grant.Setup);
        TransportValidation.ControlString(grant.DataScopeIdentity, false);
        if (grant.RequestedScope != _connection.RequestedScope || grant.Setup.Name != _name || grant.Setup.Manifest.ContractIdentity != _contract
            || ( _requestedProvider is not null && grant.Setup.LocalProviderId != _requestedProvider)
            || grant.SubjectPartition != ActorPartition || grant.Audience != Audience(_connection))
            throw new UnauthorizedAccessException("The server setup approval does not cover this account, endpoint or request.");
        CheckDeclaration(grant);
        if (requireUnexpired && grant.ExpiresAt <= _clock.GetUtcNow()) throw new RepositoryAccessRenewalRequiredException();
        return grant;
    }
    private void CheckDeclaration(ManagedClientSetupGrant grant)
    {
        if (_declaration is not { } policy) return;
        if (grant.StorageAccessId != policy.DeclarationId
            || !ScopedEncodedStore.TryGetPrefix(grant.DataScopeIdentity + "x", out var prefix) || prefix != grant.DataScopeIdentity
            || (policy.Mode == InterfaceDB.Contracts.StorageAccessMode.User && grant.SubjectPartition != grant.DataScopeIdentity))
            throw new UnauthorizedAccessException("The signed setup does not confirm the requested repository access.");
    }

    public async ValueTask ValidateAccessAsync(bool writing, CancellationToken cancellationToken = default)
    {
        if (_tokens is not null) await _tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        var grant = Volatile.Read(ref _grant) ?? throw new UnauthorizedAccessException("A server-approved client setup is required.");
        if (grant.SubjectPartition != ActorPartition)
            throw new UnauthorizedAccessException("The server setup approval belongs to another account.");
        if (UsesProvider)
        {
            if (_connection.AccountSession is { } session)
            {
                if (await session.GetCurrentAccountAsync(cancellationToken).ConfigureAwait(false) != Volatile.Read(ref _account))
                    throw new UnauthorizedAccessException("The application account has changed or signed out.");
            }
            else
            {
                // No trusted local account guard. Validate the login online before using a cache.
                await TcpEncodedEnvelopeStore.DiscoverStoreAsync(BoundConnection(), cancellationToken).ConfigureAwait(false);
            }
        }
        if (grant.ExpiresAt <= _clock.GetUtcNow()) throw new RepositoryAccessRenewalRequiredException();
    }
    public async ValueTask ObserveAsync(CompatibilityManifest manifest, CancellationToken cancellationToken = default)
    {
        var approved = Volatile.Read(ref _grant) ?? throw new InvalidOperationException("No approved setup.");
        var remaining = approved.ExpiresAt - _clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) return;
        // A lease deadline renews authorization; healthy storage is never polled for changes.
        using var renewal = new CancellationTokenSource(TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMillisecond, remaining.Ticks * 4 / 5)), _clock);
        using var observation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, renewal.Token);
        await using var listener = await TcpEncodedEnvelopeStore.ConnectCoreAsync(DataConnection(manifest) with
        { RequiredCapabilities = EncodedStoreCapabilities.Read | EncodedStoreCapabilities.Enumerate | EncodedStoreCapabilities.DurableCommits }, true, cancellationToken).ConfigureAwait(false);
        try
        {
            // A replacement host can accept the same data manifest with a different client setup.
            // Check the signed setup after subscribing so a restart cannot leave us watching a stale approval.
            var current = Validate(await ReadSignedSetupAsync(observation.Token).ConfigureAwait(false));
            if (current.Setup != approved.Setup || current.DataScopeIdentity != approved.DataScopeIdentity) return;
            await listener.ReadChangesAsync(() => { }, observation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (renewal.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { }
    }
}
