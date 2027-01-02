// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Repositories.Relationships;

internal sealed record OwnershipField(string Path, string Claim, Func<object, object?> Read)
{
    internal static OwnershipField[] Discover(Type contract) =>
        RelationshipPath.Properties(contract)
            .Where(p => p.IsDefined(typeof(StorageAccessClaimAttribute)))
            .Select(p =>
            {
                RelationshipPath.ValidateProperty(contract, p);
                if (p.PropertyType != typeof(string))
                    throw new InvalidOperationException("Storage access criteria must be strings.");
                return new OwnershipField(p.Name, p.GetCustomAttribute<StorageAccessClaimAttribute>()!.ClaimType,
                    SearchIndexDiscovery.CreateGetter([p]));
            }).ToArray();
}

internal readonly record struct OwnershipCheck(OwnershipField Field, string Value)
{
    internal bool Allows(object entity) => string.Equals(Field.Read(entity) as string, Value, StringComparison.Ordinal);
}

internal sealed record RelationshipGrant(string Identity, OwnershipCheck[] Source, OwnershipCheck[] Target)
{
    internal bool SameAs(RelationshipGrant other) => Identity == other.Identity
        && Source.AsSpan().SequenceEqual(other.Source) && Target.AsSpan().SequenceEqual(other.Target);
}

internal sealed class RelationshipAuthorization
{
    private static readonly RelationshipGrant Local = new(string.Empty, [], []);
    private readonly OwnershipField[] _source;
    private readonly OwnershipField[] _target;
    private readonly HashSet<string> _criteria;

    internal RelationshipAuthorization(Type source, Type target)
    {
        _source = OwnershipField.Discover(source);
        _target = OwnershipField.Discover(target);
        _criteria = _source.Select(s => s.Claim).ToHashSet(StringComparer.Ordinal);
        if (!_criteria.SetEquals(_target.Select(t => t.Claim)))
            throw new NotSupportedException("Both endpoints must declare the same ownership criteria.");
    }

    internal async ValueTask<RelationshipGrant> AuthorizeAsync(RelationshipDefinition definition,
        IRelationshipAccessPolicy? policy, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (policy is null)
        {
            if (_criteria.Count != 0) throw Denied();
            return Local;
        }
        var access = await policy.AuthorizeAsync(definition, token).ConfigureAwait(false);
        if (access is null || string.IsNullOrWhiteSpace(access.ScopeIdentity)) throw Denied();
        var claims = access.Claims?.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
            ?? new(StringComparer.Ordinal);
        if (!_criteria.SetEquals(claims.Keys) || claims.Values.Any(string.IsNullOrWhiteSpace)) throw Denied();

        OwnershipCheck[] Bind(OwnershipField[] fields) =>
            fields.Select(f => new OwnershipCheck(f, claims[f.Claim])).ToArray();
        return new(access.ScopeIdentity, Bind(_source), Bind(_target));
    }

    internal async ValueTask RevalidateAsync(RelationshipDefinition definition, IRelationshipAccessPolicy? policy,
        RelationshipGrant original, CancellationToken token)
    {
        if (!original.SameAs(await AuthorizeAsync(definition, policy, token).ConfigureAwait(false))) throw Denied();
    }

    private static UnauthorizedAccessException Denied() =>
        new("The relationship and both reads require authorization in the same scope.");
}
