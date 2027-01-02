// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using System.Text.Json;
using InterfaceDB.Contracts;

namespace InterfaceDB.Security.Authorization;

/// <summary>Resolves the trusted server interface once, independently of any client-sent metadata.</summary>
public interface IDeclaredStorageAccess : IDataAccessPolicy
{
    StorageAccessMode Mode { get; }
    string DeclarationId { get; }
}

/// <summary>Application-independent policy selected by a trusted, typed host registration.</summary>
public sealed class StorageAccessPolicy : IDeclaredStorageAccess
{
    private readonly IDataAccessPolicy _policy;
    public StorageAccessMode Mode { get; }
    public string? Membership { get; }
    public string DeclarationId { get; }

    private StorageAccessPolicy(StorageAccessAttribute access)
    {
        Mode = access.Mode;
        Membership = access.Membership;
        _policy = access.Mode switch
        {
            StorageAccessMode.User => new SubjectDataAccessPolicy(),
            StorageAccessMode.Membership => new ClaimDataAccessPolicy(access.Membership!),
            StorageAccessMode.Shared => new SharedPolicy(),
            _ => throw new ArgumentOutOfRangeException(nameof(access))
        };
        DeclarationId = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { "storage-access-v1", Mode.ToString(), Membership })));
    }

    /// <summary>Resolves a declared boundary for DI. Missing or conflicting declarations are configuration errors.</summary>
    public static StorageAccessPolicy For<TContract>() where TContract : class =>
        Find<TContract>() ?? throw new InvalidOperationException("The stored interface must declare StorageAccess.");

    internal static StorageAccessPolicy? Find<TContract>() where TContract : class => Cached<TContract>.Policy.Value;

    private static class Cached<TContract>
    {
        public static readonly Lazy<StorageAccessPolicy?> Policy = new(() => Discover(typeof(TContract)));
    }

    private static StorageAccessPolicy? Discover(Type contract)
    {
        if (!contract.IsInterface) throw new ArgumentException("Storage access belongs on a stored interface.");
        if (StorageAccessAttribute.Resolve(contract) is not { } first) return null;
        if (contract.GetInterfaces().Prepend(contract).SelectMany(i => i.GetProperties())
            .Any(p => p.IsDefined(typeof(StorageAccessClaimAttribute), inherit: false)))
            throw new InvalidOperationException("Keep the contract ownership policy for StorageAccessClaim fields. A repository boundary cannot replace write validation.");
        return new(first);
    }

    public DataAccessScope? Authorize(DataAccessContext context) => _policy.Authorize(context);

    // An explicit shared repository has its own reserved partition, even on a multi-account
    // host. No access to unpartitioned records, and no implicit administrative access.
    private sealed class SharedPolicy : IDataAccessPolicy
    {
        private sealed record CachedSharedScope(string Authority, DataAccessScope Scope);
        private CachedSharedScope? _cached;

        public DataAccessScope? Authorize(DataAccessContext context)
        {
            if (context.Identity?.SecurityIdentity is not { } account || context.RequestedScope is not null)
                return null;
            var cached = Volatile.Read(ref _cached);
            if (cached is not null && string.Equals(cached.Authority, account.Authority, StringComparison.Ordinal))
                return cached.Scope;
            var scope = DataAccessScope.Partitioned(JsonSerializer.Serialize(new[] { "shared-v1", account.Authority }), "shared");
            Volatile.Write(ref _cached, new(account.Authority, scope));
            return scope;
        }
    }

    // Prevent accidental reassignment via record 'with' expressions or an ambiguous DI wiring.
    internal static void ValidateBinding(StorageAccessPolicy? declaration, IDataAccessPolicy? configured)
    {
        if (declaration is not null && !ReferenceEquals(declaration, configured))
            throw new InvalidOperationException("An interface-declared storage policy cannot be replaced. Apply additional restrictions through host authorization.");
    }
}
