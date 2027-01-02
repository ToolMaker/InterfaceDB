// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text.Json;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Networking.Tcp.Repositories;

internal interface IBoundAccountTokenProvider : IAccessTokenProvider
{
    AccountIdentity Identity { get; }
}

/// <summary>JWT routing and account-switch guard only. Authentication and permissions are
/// enforced by the host. Never treat a parsed token as permission to open a new cache.</summary>
internal sealed class BoundTokenProvider(IAccessTokenProvider inner, bool managedSetup = false) : IBoundAccountTokenProvider
{
    // Bind the repository to the principal. Only the credential provider owns token caching.
    private AccountIdentity? _identity;
    public AccountIdentity Identity => Volatile.Read(ref _identity)
        ?? throw new InvalidOperationException("No token identity has been read.");

    public async ValueTask<AccessToken> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        var token = await inner.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        AccountIdentity account;
        try
        {
            if (token.Value.Length > TransportValidation.MaximumAccessTokenBytes) throw new FormatException();
            var parts = token.Value.Split('.');
            if (parts.Length != 3) throw new FormatException();
            var encoded = parts[1].Replace('-', '+').Replace('_', '/');
            using var payload = JsonDocument.Parse(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '=')));
            string Claim(string name)
            {
                string? found = null;
                foreach (var prop in payload.RootElement.EnumerateObject())
                {
                    if (!prop.NameEquals(name)) continue;
                    if (found is not null || prop.Value.ValueKind != JsonValueKind.String) throw new FormatException();
                    var value = prop.Value.GetString();
                    if (value is not { Length: > 0 and <= 4096 } || string.IsNullOrWhiteSpace(value)) throw new FormatException();
                    found = value;
                }
                return found ?? throw new FormatException();
            }
            account = new(Claim("iss"), Claim("sub"));
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException)
        { throw Denied("A bounded JWT with one issuer and subject is required."); }
        if (Interlocked.CompareExchange(ref _identity, account, null) is { } previous && previous != account)
            throw Denied("The repository belongs to another signed-in account. Create a new repository after switching accounts.");
        return token;
    }

    private Exception Denied(string message) => managedSetup
        ? new UnauthorizedAccessException(message) : new InvalidOperationException(message);
}
