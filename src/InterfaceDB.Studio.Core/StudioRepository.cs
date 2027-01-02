// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Tools.Designer.Workspace;

/// <summary>An existing application-owned repository already restricted to the specified dataset.
/// The owner comes from the trusted binding, never from a Studio request. Studio borrows the repository.</summary>
public sealed class StudioRepository<T> where T : class, IStoredContract<T>
{
    // A replacement store with a reused alias or generation can never see the old store's entries.
    // The cache key contains only an opaque value, so the cache cannot keep the repository alive.
    private sealed class Instance { public Guid Id { get; } = Guid.NewGuid(); }
    private static readonly ConditionalWeakTable<IRepository<T>, Instance> Instances = new();
    private readonly string _authority;
    private readonly string? _user;
    private readonly string? _membership;
    private readonly string? _value;
    internal IRepository<T> Records { get; }
    internal string Access => _user is not null ? "User" : _membership is not null ? $"Membership · {_membership}" : "Shared";

    private StudioRepository(IRepository<T> records, string authority, string? user, string? membership, string? value)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentException.ThrowIfNullOrWhiteSpace(authority);
        Records = records;
        (_authority, _user, _membership, _value) = (authority, user, membership, value);
    }

    public static StudioRepository<T> ForUser(IRepository<T> records, AccountIdentity owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner.Subject);
        return new(records, owner.Authority, owner.Subject, null, null);
    }

    public static StudioRepository<T> ForMembership(IRepository<T> records, string authority, string name, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return new(records, authority, null, name, value);
    }

    public static StudioRepository<T> Shared(IRepository<T> records, string authority)
        => new(records, authority, null, null, null);

    internal bool SameDataSet(StudioRepository<T> other) =>
        ReferenceEquals(Records, other.Records) && _authority == other._authority &&
        _user == other._user && _membership == other._membership && _value == other._value;

    internal StudioCacheKey Key(string alias, ISecurityIdentity caller, Guid snapshot, int? offset, GroupQuery? group) =>
        new(alias, _authority, caller.UserId, _membership, _value, Instances.GetValue(Records, static _ => new()).Id,
            snapshot, offset, group);

    internal bool Allows(ISecurityIdentity caller, StorageAccessAttribute? declaration)
    {
        if (caller.Authority != _authority) return false;
        if (_user is not null)
            return caller.UserId == _user && (declaration is null || declaration.Mode == StorageAccessMode.User);
        if (_membership is not null)
            return (declaration is null || (declaration.Mode == StorageAccessMode.Membership && declaration.Membership == _membership))
                && caller.Memberships.TryGetValue(_membership, out var values)
                && values.Contains(_value, StringComparer.Ordinal);
        return declaration is null || declaration.Mode == StorageAccessMode.Shared;
    }
}

/// <summary>The host opts in individual properties. An empty list exposes only the design.
/// Use dot-separated paths such as Items.Title to project an embedded value or collection.</summary>
public sealed record StudioStoreOptions(string Alias)
{
    public StudioLayerOptions? Layers { get; init; }
    public string[] Fields { get; init; } = [];
    public Type[]? Implementations { get; init; }
    /// <summary>Existing InterfaceDB registration key, used only to match relationship metadata.</summary>
    public string? RepositoryKey { get; init; }
}
