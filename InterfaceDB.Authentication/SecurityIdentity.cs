// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Frozen;
using System.Security.Claims;
using System.Text;
using System.Text.Json;

namespace InterfaceDB.Security.Authentication;

/// <summary>Provider-independent, server-authenticated account and its named sets of permitted values.</summary>
public interface ISecurityIdentity
{
    string Authority { get; }
    string UserId { get; }
    IReadOnlyDictionary<string, IReadOnlyCollection<string>> Memberships { get; }
}

/// <summary>An immutable snapshot. Refreshing access requires a new authenticated session.</summary>
public sealed class SecurityIdentity : ISecurityIdentity
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public string Authority { get; }
    public string UserId { get; }
    public IReadOnlyDictionary<string, IReadOnlyCollection<string>> Memberships { get; }

    public SecurityIdentity(string authority, string userId,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>>? memberships = null)
    {
        Authority = Required(authority);
        UserId = Required(userId);
        var snapshot = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal);
        if (memberships is not null)
            foreach (var (name, values) in memberships)
            {
                ArgumentNullException.ThrowIfNull(values);
                snapshot.Add(Required(name), values.Select(Required).ToFrozenSet(StringComparer.Ordinal));
            }
        Memberships = snapshot.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static string Required(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || Utf8.GetByteCount(value) > 4096)
            throw new ArgumentException("Security identifiers must be nonempty and at most 4096 UTF-8 bytes.");
        return value;
    }

    internal static SecurityIdentity Snapshot(ISecurityIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return identity as SecurityIdentity ?? new(identity.Authority, identity.UserId,
            identity.Memberships ?? throw new ArgumentException("A membership collection is required."));
    }

    internal static IReadOnlyDictionary<string, string> FreezeMappings(IReadOnlyDictionary<string, string> mappings)
    {
        ArgumentNullException.ThrowIfNull(mappings);
        if (mappings.Count > 64) throw new ArgumentException("Register at most 64 membership mappings.");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, source) in mappings)
        {
            if (Utf8.GetByteCount(Required(name)) > 1024 || Utf8.GetByteCount(Required(source)) > 1024)
                throw new ArgumentException("Membership names must fit within 1024 UTF-8 bytes.");
            if (name is "iss" or "sub")
                throw new ArgumentException("A membership alias cannot replace an account identifier.");
            result.Add(name, source);
        }
        return result.ToFrozenDictionary(StringComparer.Ordinal);
    }

    // Compatibility adapter for existing providers returning a ClaimsPrincipal. Provider-specific
    // claim names stay here, outside storage, policy evaluation and account receipts.
    internal static SecurityIdentity? FromPrincipal(ClaimsPrincipal? principal,
        IReadOnlyDictionary<string, string>? mappings = null)
    {
        if (principal?.Identity?.IsAuthenticated != true) return null;
        string? Single(string type)
        {
            var claims = principal.FindAll(type).Take(2).ToArray();
            return claims.Length == 1 && claims[0].Type == type ? claims[0].Value : null;
        }
        if (Single("iss") is not { } authority || Single("sub") is not { } user) return null;
        try { return FromClaims(authority, user, principal.Claims, mappings); }
        catch (ArgumentException) { return null; }
    }

    internal static SecurityIdentity FromClaims(string authority, string user, IEnumerable<Claim> claims,
        IReadOnlyDictionary<string, string>? mappings)
    {
        var raw = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal);
        foreach (var group in claims.GroupBy(c => c.Type, StringComparer.Ordinal))
        {
            // Invalid or irrelevant claims must never grant a partial membership.
            try
            {
                var values = new HashSet<string>(StringComparer.Ordinal);
                foreach (var claim in group)
                {
                    if (claim.ValueType != "JSON_ARRAY") values.Add(Required(claim.Value));
                    else
                    {
                        using var array = JsonDocument.Parse(claim.Value);
                        if (array.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException();
                        foreach (var element in array.RootElement.EnumerateArray())
                        {
                            if (element.ValueKind != JsonValueKind.String) throw new JsonException();
                            values.Add(Required(element.GetString()!));
                        }
                    }
                }
                raw.Add(Required(group.Key), values);
            }
            catch (Exception error) when (error is ArgumentException or JsonException) { }
        }
        if (mappings is null || mappings.Count == 0) return new(authority, user, raw);

        // Resolve against the original source only. An absent mapped claim never falls back to
        // a similarly named claim supplied by the provider, or to another alias.
        var mapped = new Dictionary<string, IReadOnlyCollection<string>>(raw, StringComparer.Ordinal);
        foreach (var (name, source) in mappings)
            if (raw.TryGetValue(source, out var values)) mapped[name] = values;
            else mapped.Remove(name);
        return new(authority, user, mapped);
    }
}
