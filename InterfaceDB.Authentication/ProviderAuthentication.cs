// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Claims;

namespace InterfaceDB.Security.Authentication;

/// <summary>A stable provider authority and account ID. Neither value is a credential.</summary>
public sealed record AccountIdentity(string Authority, string Subject);

/// <summary>Opaque provider credentials. Never log or persist Secret.</summary>
public sealed class AuthenticationCredentials(string scheme, string secret)
{
    public string Scheme { get; } = scheme;
    public string Secret { get; } = secret;
    public override string ToString() => "[REDACTED AUTHENTICATION CREDENTIALS]";
}

/// <summary>Optional server-supplied network context. The client cannot supply the source address.</summary>
public interface IClientAddressAuthentication : IAuthenticationProvider
{
    ValueTask<AuthenticatedIdentity> AuthenticateFromAsync(AuthenticationCredentials credentials,
        System.Net.IPAddress? address, CancellationToken cancellationToken = default);
}

public interface IClientAddressRegistration : IDatabaseAccountManager
{
    ValueTask<AccountIdentity> CreateFromAsync(string username, string password, AuthenticatedIdentity? actor,
        System.Net.IPAddress? address, CancellationToken cancellationToken = default);
}

public interface IClientCredentialsProvider
{
    ValueTask<AuthenticationCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default);
}

/// <summary>Trusted application session guard for an already authenticated provider account.
/// Return null on logout. This value can deny cached access, never grant server access.</summary>
public interface IClientAccountSession
{
    ValueTask<AccountIdentity?> GetCurrentAccountAsync(CancellationToken cancellationToken = default);
}

/// <summary>Server-owned authentication. A provider must revalidate account state for active sessions.</summary>
public interface IAuthenticationProvider
{
    bool RequiresDataIsolation { get; }
    ValueTask ValidateConfigurationAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    ValueTask<AuthenticatedIdentity> AuthenticateAsync(AuthenticationCredentials credentials, CancellationToken cancellationToken = default);
    ValueTask<bool> IsSessionValidAsync(AuthenticatedIdentity identity, CancellationToken cancellationToken = default);
}

/// <summary>Optional login for one authenticated TLS connection. The transport owns
/// the returned login and must never transfer it to another connection or client.</summary>
public interface IConnectionLoginProvider : IAuthenticationProvider
{
    ValueTask<(AuthenticatedIdentity Identity, IConnectionLogin Login)> AuthenticateConnectionAsync(
        AuthenticationCredentials credentials, System.Net.IPAddress? address, CancellationToken cancellationToken = default);
}

/// <summary>Recreate a current identity from the server's account store for another
/// lease on the same connection. Expiry is absolute. Retain no credentials or grants.</summary>
public interface IConnectionLogin
{
    ValueTask<AuthenticatedIdentity> RevalidateAsync(CancellationToken cancellationToken = default);
}

/// <summary>Adapts existing JWT validation to the provider-independent boundary.</summary>
public sealed class JwtAuthenticationProvider(IAccessTokenValidator validator, TimeProvider? timeProvider = null) : IAuthenticationProvider
{
    private readonly IAccessTokenValidator _validator = validator ?? throw new ArgumentNullException(nameof(validator));
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    public bool RequiresDataIsolation => false;
    public ValueTask<AuthenticatedIdentity> AuthenticateAsync(AuthenticationCredentials credentials, CancellationToken cancellationToken = default)
        => credentials.Scheme == "jwt" ? _validator.ValidateAsync(credentials.Secret, cancellationToken)
            : ValueTask.FromException<AuthenticatedIdentity>(new UnauthorizedAccessException("Authentication failed."));
    public ValueTask<bool> IsSessionValidAsync(AuthenticatedIdentity identity, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(identity.Principal.Identity?.IsAuthenticated == true && identity.ExpiresAt > _clock.GetUtcNow());
}

public static class AuthenticatedIdentityExtensions
{
    public static AccountIdentity GetAccountIdentity(this AuthenticatedIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.SecurityIdentity is not { } account || account.Authority.Length > 1024 || account.UserId.Length > 1024)
            throw new UnauthorizedAccessException("Invalid account identity.");
        return new(account.Authority, account.UserId);
    }
}
