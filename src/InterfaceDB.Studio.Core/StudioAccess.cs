// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Claims;
using System.Text.Json;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Tools.Designer.Workspace;

/// <summary>Bind trusted configuration at the host. Set exactly one entry rule, plus an optional data role.</summary>
public sealed record StudioAccessOptions
{
    public string? RequiredRole { get; init; }
    public string? RequiredClaim { get; init; }
    public string? RequiredValue { get; init; }
    public string? DataRole { get; init; }
    // Keycloak roles must be explicitly selected. The default is the provider's role claim.
    public bool KeycloakRealmRoles { get; init; }
    public string? KeycloakClientId { get; init; }
}

public interface IStudioAccessPolicy
{
    bool CanOpen(AuthenticatedIdentity identity);
    bool CanRead(AuthenticatedIdentity identity);
}

public sealed class StudioAccessPolicy : IStudioAccessPolicy
{
    private readonly StudioAccessOptions _options;
    private readonly TimeProvider _clock;

    public StudioAccessPolicy(StudioAccessOptions options, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        static bool Invalid(string? text) => text is not null &&
            (string.IsNullOrWhiteSpace(text) || text.Length > 256 || text != text.Trim());
        if (Invalid(options.RequiredRole) || Invalid(options.RequiredClaim) || Invalid(options.RequiredValue)
            || Invalid(options.KeycloakClientId) || Invalid(options.DataRole)
            || (options.RequiredRole is null) == (options.RequiredClaim is null)
            || (options.RequiredClaim is null) != (options.RequiredValue is null)
            || (options.KeycloakClientId is not null && options.KeycloakRealmRoles))
            throw new ArgumentException("Configure one Studio role or one exact claim and value, with at most one Keycloak role source.");
        _options = options;
        _clock = clock ?? TimeProvider.System;
    }

    public bool CanOpen(AuthenticatedIdentity identity)
    {
        if (identity?.Principal?.Identity is not ClaimsIdentity { IsAuthenticated: true } principal ||
            identity.ExpiresAt <= _clock.GetUtcNow() || identity.SecurityIdentity is null) return false;
        return _options.RequiredRole is { } role
            ? HasRole(principal, role)
            : principal.Claims.Any(c => c.Type == _options.RequiredClaim && c.Value == _options.RequiredValue);
    }

    public bool CanRead(AuthenticatedIdentity identity) => CanOpen(identity) &&
        (_options.DataRole is null || HasRole((ClaimsIdentity)identity.Principal.Identity!, _options.DataRole));

    private bool HasRole(ClaimsIdentity principal, string role)
    {
        if (!_options.KeycloakRealmRoles && _options.KeycloakClientId is null)
            return principal.Claims.Any(c => c.Type == principal.RoleClaimType && c.Value == role);

        var type = _options.KeycloakRealmRoles ? "realm_access" : "resource_access";
        var claims = principal.Claims.Where(c => c.Type == type).Take(2).ToArray();
        if (claims.Length != 1 || claims[0].Value.Length > 16_384) return false;
        try
        {
            using var raw = JsonDocument.Parse(claims[0].Value, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            var obj = raw.RootElement;
            if (obj.ValueKind != JsonValueKind.Object) return false;
            if (_options.KeycloakClientId is { } client && (!obj.TryGetProperty(client, out obj) || obj.ValueKind != JsonValueKind.Object))
                return false;
            if (!obj.TryGetProperty("roles", out var roles) || roles.ValueKind != JsonValueKind.Array) return false;
            var found = false;
            foreach (var entry in roles.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String) return false;
                found |= entry.ValueEquals(role);
            }
            return found;
        }
        catch (JsonException) { return false; }
    }
}
