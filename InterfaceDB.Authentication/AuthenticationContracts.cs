// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Claims;

namespace InterfaceDB.Security.Authentication;

/// <summary>A bearer credential. Never log Value or serialize this object into diagnostics.</summary>
public sealed class AccessToken(string value, DateTimeOffset? expiresAt = null)
{
    public string Value { get; } = value ?? throw new ArgumentNullException(nameof(value));
    public DateTimeOffset? ExpiresAt { get; } = expiresAt;
    public override string ToString() => "[REDACTED ACCESS TOKEN]";
}

public interface IAccessTokenProvider
{
    ValueTask<AccessToken> GetAccessTokenAsync(CancellationToken cancellationToken = default);
}

public interface IAccessTokenValidator
{
    ValueTask<AuthenticatedIdentity> ValidateAsync(string token, CancellationToken cancellationToken = default);
}

/// <summary>Provider-authenticated session. Host authorization must still approve the requested store.</summary>
public sealed record AuthenticatedIdentity(ClaimsPrincipal Principal, DateTimeOffset ExpiresAt, string AuthorityId)
{
    private readonly ISecurityIdentity? _account;
    private readonly ClaimsPrincipal? _authenticatedPrincipal;

    /// <summary>Use this overload for a provider with its own identifier scheme. The principal
    /// remains available for role checks and must have an authenticated identity.</summary>
    public AuthenticatedIdentity(ClaimsPrincipal principal, DateTimeOffset expiresAt, string authorityId,
        ISecurityIdentity securityIdentity) : this(principal, expiresAt, authorityId)
    {
        if (principal?.Identity?.IsAuthenticated != true) throw new UnauthorizedAccessException("Authentication required.");
        _authenticatedPrincipal = principal;
        _account = global::InterfaceDB.Security.Authentication.SecurityIdentity.Snapshot(securityIdentity);
    }

    /// <summary>Older providers can continue supplying their validated issuer and subject claims.</summary>
    public ISecurityIdentity? SecurityIdentity => _account is null
        ? global::InterfaceDB.Security.Authentication.SecurityIdentity.FromPrincipal(Principal)
        : ReferenceEquals(Principal, _authenticatedPrincipal) && Principal.Identity?.IsAuthenticated == true ? _account : null;
}
