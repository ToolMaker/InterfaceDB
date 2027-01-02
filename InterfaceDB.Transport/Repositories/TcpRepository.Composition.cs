// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Globalization;
using System.Net.Sockets;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Synchronization;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Networking.Tcp.Repositories;

public sealed partial class TcpRepository<TContract> : InterfaceDB.Repositories.Synchronization.IRepositoryWriteSession<TContract> where TContract : class, IStoredContract<TContract>
{
    bool IRepositoryWriteSession<TContract>.ReturnsCanonicalValues => _options.RecordProjection is not null;
    bool IRepositoryWriteSession<TContract>.SupportsComposition => _options.RecordProjection is null || _options.RecordSync is not null;

    ValueTask<TResult> InterfaceDB.Repositories.Synchronization.IRepositoryWriteSession<TContract>.ExecuteAsync<TResult>(
        Func<InterfaceDB.Repositories.IEnvelopeMetadataRepository<TContract>, ValueTask<TResult>> operation,
        CancellationToken cancellationToken) => WithRepositoryAsync(operation, cancellationToken);

    IRepositoryWriteSequence<TContract>? IRepositoryWriteSession<TContract>.BeginWriteSequence()
        => CanReusePlainKeyMetadata ? new WriteSequence(this) : null;

    // This directory is private to one serialized composition. Other calls may
    // interleave between leases and must not advance the owner's position.
    internal sealed class WriteSequence(TcpRepository<TContract> owner) : IRepositoryWriteSequence<TContract>
    {
        internal RepositoryKeyDirectory Directory { get; } = new();
        internal IReadOnlyCollection<string>? Changes { get; set; }

        public ValueTask<TResult> ExecuteAsync<TResult>(
            Func<IEnvelopeMetadataRepository<TContract>, IReadOnlyCollection<string>?, ValueTask<TResult>> operation,
            CancellationToken cancellationToken)
            => owner.WithRepositoryAsync(endpoint => operation(endpoint, Changes), cancellationToken,
                new ReadPlan((lease, _) => ValueTask.FromResult(new PreparedSource(lease, Writes: this))), Access.Keyed);
    }

    public ValueTask<string> GetCacheIdentityAsync(CancellationToken cancellationToken = default)
        => CacheKeyAsync(includeVersion: true, cancellationToken);

    public ValueTask<string> GetCachePartitionAsync(CancellationToken cancellationToken = default)
        => CacheKeyAsync(includeVersion: false, cancellationToken);

    private async ValueTask<string> CacheKeyAsync(bool includeVersion, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!await _gate.WaitAsync(_options.AdmissionTimeout, cancellationToken).ConfigureAwait(false))
            throw new TimeoutException("Timed out validating the repository account.");
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await EnsureScopeAsync(cancellationToken, validateAccount: true).ConfigureAwait(false);
            var identity = CurrentAccount;
            var endpoint = new[]
            {
                _options.Connection.Host, _options.Connection.Port.ToString(CultureInfo.InvariantCulture),
                _options.Connection.TargetHost, _options.Connection.StoreAlias,
                _options.Connection.Manifest.ContractIdentity
            };
            string?[] fields = includeVersion
                ? [.. endpoint, _options.Connection.Manifest.ContractVersion, identity.Authority, identity.Subject,
                    "data-policy-v1", Volatile.Read(ref _scopeIdentity)]
                : ["managed-partition-v1", .. endpoint, identity.Authority, identity.Subject, _options.Connection.RequestedScope,
                    _options.Connection.RequiredStorageAccess, Volatile.Read(ref _scopeIdentity)];
            // Keep existing cache identities stable; new formats must not reuse their pending-write namespace.
            if (_options.RecordProjection is not null)
                fields = [.. fields, includeVersion ? _options.Connection.Manifest.EnvelopeFormat
                    : _options.RecordSync is null ? "record-v1" : "synchronized-record-v1"];
            else if (includeVersion && _options.SerializerEnvelopeFormat != TcpRepositoryOptions<TContract>.EnvelopeFormat)
                fields = [.. fields, _options.SerializerEnvelopeFormat];
            var descriptor = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(fields);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(descriptor));
        }
        finally { _gate.Release(); }
    }

    private readonly SemaphoreSlim _scopeGate = new(1, 1);
    private bool _scopeLoaded;

    private async ValueTask EnsureScopeAsync(CancellationToken token, bool validateAccount = false, bool openingLease = false)
    {
        await _scopeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_scopeLoaded && !validateAccount) return;
            if (_tokens is not null) await _tokens.GetAccessTokenAsync(token).ConfigureAwait(false);
            else await ValidateProviderAccountAsync(token, openingLease).ConfigureAwait(false);
            if (_scopeLoaded) return;
            var actor = CurrentAccount;
            var keyFields = new[] {
                "scope-approval-v1", _options.Connection.Host, _options.Connection.Port.ToString(CultureInfo.InvariantCulture),
                _options.Connection.TargetHost, _options.Connection.StoreAlias, _options.Connection.Manifest.ContractIdentity,
                actor.Authority, actor.Subject, _options.Connection.RequestedScope };
            if (_options.Connection.RequiredStorageAccess is { } declaration)
                keyFields = [.. keyFields, declaration];
            if (_options.RecordProjection is not null)
                keyFields = [.. keyFields, _options.Connection.Manifest.EnvelopeFormat];
            var keyBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(keyFields);
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(keyBytes));
            var persistence = _options.ScopeApprovalStore;
            var needsApproval = _tokens is not null && _options.Connection.RequiredStorageAccess is not null
                && _options.ValidateApprovedAccountAsync is null;
            if (persistence is not null && await persistence.ReadAsync(key, token).ConfigureAwait(false) is { } remembered)
            {
                if (remembered != DataAccessScope.Unrestricted.Identity
                    && (!ScopedEncodedStore.TryGetPrefix(remembered + "x", out var prefix) || prefix != remembered))
                    throw new InvalidDataException("Invalid stored data scope identity.");
                BindScope(remembered);
                needsApproval = false;
            }
            if (Volatile.Read(ref _scopeIdentity) is null || needsApproval)
            {
                var approval = await TcpEncodedEnvelopeStore.DiscoverStoreAsync(_options.Connection with
                    { TokenProvider = _tokens }, token).ConfigureAwait(false);
                BindScope(approval.ScopeIdentity);
            }
            BindScope(_scopeIdentity!);
            if (persistence is not null) await persistence.WriteAsync(key, _scopeIdentity!, token).ConfigureAwait(false);
            _scopeLoaded = true;
        }
        finally { _scopeGate.Release(); }
    }

    private async ValueTask ValidateProviderAccountAsync(CancellationToken token, bool openingLease)
    {
        if (_options.ValidateApprovedAccountAsync is { } validate && _accountIdentity is not null && _scopeIdentity is not null)
        {
            await validate(token).ConfigureAwait(false);
            return;
        }
        var connection = _options.Connection with
        {
            NegotiateConcurrentUpdates = CanOfferConcurrentUpdates,
            ExpectedAccountIdentity = Volatile.Read(ref _accountIdentity),
            ExpectedScopeIdentity = Volatile.Read(ref _scopeIdentity)
        };
        // Only the first typed operation owns both the repository and scope gates.
        // Independent subscriptions and persistent approvals must never park a socket here.
        if (openingLease && connection.UseDiscoveryLogin && _options.ScopeApprovalStore is null
            && _options.ValidateApprovedAccountAsync is null)
        {
            await using var discovery = await _sessions.OpenDiscoveryAsync(connection, token).ConfigureAwait(false);
            BindAccount(discovery.AccountIdentity);
            BindScope(discovery.ScopeIdentity);
            await discovery.CompleteAsync(token).ConfigureAwait(false);
            return;
        }
        var approval = await TcpEncodedEnvelopeStore.DiscoverStoreAsync(connection, token).ConfigureAwait(false);
        BindAccount(approval.AccountIdentity);
        BindScope(approval.ScopeIdentity);
    }

    public StorageDurabilityMode CommitDurability => _options.CommitDurability;

    public ValueTask<TContract> SaveWithExtensionMetadataAsync(TContract detachedEntity, string? existingEnvelopeCacheKey,
        byte[]? extensionMetadata, EnvelopeWriteCondition condition, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(repository => repository.SaveWithExtensionMetadataAsync(detachedEntity,
            existingEnvelopeCacheKey, extensionMetadata, condition, cancellationToken), cancellationToken, access: Access.Keyed);

    public ValueTask<TContract> SaveWithExtensionMetadataAsync(TContract detachedEntity, string? existingEnvelopeCacheKey,
        byte[]? extensionMetadata, CancellationToken cancellationToken = default)
        => WithRepositoryAsync(repository => repository.SaveWithExtensionMetadataAsync(detachedEntity,
            existingEnvelopeCacheKey, extensionMetadata, cancellationToken), cancellationToken, access: Access.Keyed);

}

/// <summary>Conservative read fallback classification. Authentication, corruption and uncertain commits are never outages.</summary>
public static class TcpRepositoryAvailability
{
    public static bool IsUnavailable(Exception exception) => exception switch
    {
        RemoteRepositoryCommitOutcomeUnknownException => false,
        InterfaceDB.Security.Authentication.TokenAcquisitionException token => token.Failure is
            InterfaceDB.Security.Authentication.TokenAcquisitionFailure.Timeout or InterfaceDB.Security.Authentication.TokenAcquisitionFailure.Network,
        RemoteStoreException remote => remote.Code is RemoteErrorCode.Busy or RemoteErrorCode.DeadlineExceeded,
        SocketException or TimeoutException or RepositoryEndpointUnavailableException => true,
        OperationCanceledException => true, // Composition first checks the caller's cancellation token.
        EndOfStreamException => true,
        IOException io when io.InnerException is SocketException => true,
        _ => false
    };
}
