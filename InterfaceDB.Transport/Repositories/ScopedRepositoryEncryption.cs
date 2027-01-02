// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json;
using InterfaceDB.Contracts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp.Repositories;

/// <summary>Non-secret identifiers for one approved dataset. Stable across token and schema refreshes.
/// ScopeId is the key-ring lookup name. It is never an encryption key or proof of authorization.</summary>
public sealed class RepositoryKeyScope
{
    public string StoreAlias { get; }
    public string ContractIdentity { get; }
    public StorageAccessMode Mode { get; }
    public string? Membership { get; }
    public string Partition { get; }
    public string ScopeId { get; }

    /// <summary>For trusted adapters that already authorized the identity and selected the partition.
    /// This constructs a routing identifier only. The resolver must independently authorize key access.</summary>
    public static RepositoryKeyScope ForApprovedPartition<T>(string alias, CompatibilityManifest manifest,
        DataAccessScope authorizedScope) where T : class, IStoredContract<T>
    {
        ArgumentNullException.ThrowIfNull(authorizedScope);
        ArgumentNullException.ThrowIfNull(manifest);
        manifest.Validate();
        TransportValidation.Alias(alias);
        return new(alias, manifest.ContractIdentity, StorageAccessPolicy.For<T>(), authorizedScope.Identity);
    }

    internal RepositoryKeyScope(string alias, string contractIdentity, StorageAccessPolicy access, string partition)
    {
        if (!ScopedEncodedStore.IsCanonicalPartition(partition))
            throw new UnauthorizedAccessException("Scoped encryption requires an approved data partition.");
        StoreAlias = alias;
        ContractIdentity = contractIdentity;
        Mode = access.Mode;
        Membership = access.Membership;
        Partition = partition;
        ScopeId = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { "InterfaceDB.RepositoryKeys.v1", StoreAlias, ContractIdentity, access.DeclarationId, Partition })));
    }

    /// <summary>For a trusted, operator-authorized TcpStoreVersion callback over physical store keys only.
    /// Do not use a client-supplied key to authorize a vault lookup. The returned record key omits the host prefix.</summary>
    public static RepositoryKeyScope ForStoredRecord<T>(string alias, CompatibilityManifest manifest,
        string physicalKey, out string recordKey) where T : class, IStoredContract<T>
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalKey);
        manifest.Validate();
        TransportValidation.Alias(alias);
        if (!ScopedEncodedStore.TryGetPrefix(physicalKey, out var partition))
            throw new InvalidDataException("A scoped migration requires a partitioned record.");
        recordKey = physicalKey[partition.Length..];
        if (recordKey == RepositoryRevisionStore.ClockKey || string.IsNullOrWhiteSpace(recordKey))
            throw new InvalidDataException("A data record is required.");
        return new(alias, manifest.ContractIdentity, StorageAccessPolicy.For<T>(), partition);
    }

    /// <summary>Build the normal TCP record context using the logical key returned by ForStoredRecord.</summary>
    public byte[] RecordContext<T>(IDbContractConfigDto<T> contract, string recordKey) where T : class, IStoredContract<T>
        => StorageEncryptionContext.Create(contract, "tcp-repository-v1:" + StoreAlias, recordKey);

    /// <summary>Use only a key ring provisioned for this scope by a trusted resolver.</summary>
    public IContextualEncryptor CreateEncryptor(IRotatingKeyProvider keys) => new ScopedAesGcmEncryptor(ScopeId, keys);
}

/// <summary>Application-supplied, authorized key-ring lookup. Use distinct keys for each ScopeId,
/// immutable key IDs, and separate vault namespaces for independent deployments. Providers are borrowed.</summary>
public interface IRepositoryKeyResolver
{
    ValueTask<IRotatingKeyProvider> ResolveAsync(RepositoryKeyScope scope, CancellationToken cancellationToken = default);
}

/// <summary>A fixed map for one trusted application session. Enroll only authorized datasets.
/// Key rotation stays inside each provider. Replace the map when membership changes.</summary>
public sealed class RepositoryKeyRingResolver : IRepositoryKeyResolver
{
    private readonly FrozenDictionary<string, IRotatingKeyProvider> _rings;

    public RepositoryKeyRingResolver(IEnumerable<(RepositoryKeyScope Scope, IRotatingKeyProvider Keys)> approved)
    {
        ArgumentNullException.ThrowIfNull(approved);
        var rings = new Dictionary<string, IRotatingKeyProvider>(StringComparer.Ordinal);
        var providers = new HashSet<IRotatingKeyProvider>(ReferenceEqualityComparer.Instance);
        foreach (var (scope, keys) in approved)
        {
            ArgumentNullException.ThrowIfNull(scope);
            ArgumentNullException.ThrowIfNull(keys);
            if (!rings.TryAdd(scope.ScopeId, keys) || !providers.Add(keys))
                throw new ArgumentException("Each approved dataset needs its own unique key provider.", nameof(approved));
        }
        _rings = rings.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public ValueTask<IRotatingKeyProvider> ResolveAsync(RepositoryKeyScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();
        return _rings.TryGetValue(scope.ScopeId, out var ring) ? ValueTask.FromResult(ring)
            : throw new CryptographicException("No key ring was provisioned for the approved repository.");
    }
}

/// <summary>A trusted remote adapter approves the account and dataset before providing the
/// same contextual serializer for its managed cache. Keep it within this login's lifetime.</summary>
public interface IApprovedRepositoryEncryption<T> where T : class, IStoredContract<T>
{
    ValueTask<IContextualObjectSerializer<T>> GetEncryptionAsync(CancellationToken cancellationToken = default);
}

public sealed partial class TcpRepository<TContract> : IApprovedRepositoryEncryption<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private IContextualObjectSerializer<TContract>? _approvedEncryption;

    // Called under _gate, only after a verified live session or signed, unexpired managed approval.
    private async ValueTask<IContextualObjectSerializer<TContract>> BindEncryptionAsync(string partition, CancellationToken token)
    {
        if (_approvedEncryption is { } existing) return existing;
        if ((_options.ScopedKeys ?? _options.CacheKeys) is not { } resolver)
            throw new InvalidOperationException("The remote adapter has no scoped key resolver.");
        var scope = new RepositoryKeyScope(_options.Connection.StoreAlias, _options.Connection.Manifest.ContractIdentity,
            StorageAccessPolicy.For<TContract>(), partition);
        IRotatingKeyProvider keys;
        try
        {
            keys = await resolver.ResolveAsync(scope, token).ConfigureAwait(false)
                ?? throw new CryptographicException();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            token.ThrowIfCancellationRequested();
            throw new CryptographicException("No encryption key provider is available for the approved repository.");
        }
        var encryptor = scope.CreateEncryptor(keys);
        var serializer = new EncryptingObjectSerializer<TContract>((IRevisionObjectSerializer<TContract>)_serializer,
            encryptor, Math.Min(_options.StoragePolicy.MaximumStoredObjectBytes, _options.Connection.Limits.MaximumPayloadBytes));
        token.ThrowIfCancellationRequested();
        return _approvedEncryption = serializer;
    }

    async ValueTask<IContextualObjectSerializer<TContract>> IApprovedRepositoryEncryption<TContract>.GetEncryptionAsync(CancellationToken token)
    {
        if (_options.ScopedKeys is null && _options.CacheKeys is null)
            throw new InvalidOperationException("Configure scoped encryption before requesting an approved serializer.");
        if (!await _gate.WaitAsync(_options.AdmissionTimeout, token).ConfigureAwait(false))
            throw new TimeoutException("Timed out waiting for the approved repository serializer.");
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await EnsureScopeAsync(token, validateAccount: true).ConfigureAwait(false);
            if (_options.ValidateApprovedAccountAsync is { } validate)
            {
                await validate(token).ConfigureAwait(false);
                if (_scopeIdentity != _options.Connection.ExpectedScopeIdentity)
                    throw new UnauthorizedAccessException("The approved encryption scope changed.");
            }
            else
            {
                // A cache hint alone cannot authorize a vault lookup.
                var approval = await TcpEncodedEnvelopeStore.DiscoverStoreAsync(_options.Connection with
                {
                    TokenProvider = _tokens, ExpectedScopeIdentity = _scopeIdentity, ExpectedAccountIdentity = _accountIdentity
                }, token).ConfigureAwait(false);
                BindAccount(approval.AccountIdentity);
                BindScope(approval.ScopeIdentity);
            }
            return await BindEncryptionAsync(_scopeIdentity!, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
