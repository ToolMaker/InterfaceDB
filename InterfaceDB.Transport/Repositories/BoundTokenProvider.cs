using System.Text.Json;
using Idb.Authentication;

namespace Idb.Transport.Repositories;

/// <summary>JWT routing and account-switch guard only. Authentication and permissions are
/// enforced by the host. Never treat a parsed token as permission to open a new cache.</summary>
internal sealed class BoundTokenProvider(IAccessTokenProvider inner, bool managedSetup = false) : IAccessTokenProvider
{
    private AccountIdentity? _identity;
    internal AccountIdentity Identity => Volatile.Read(ref _identity)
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
                var claims = payload.RootElement.EnumerateObject().Where(p => p.Name == name).Take(2).ToArray();
                return claims.Length == 1 && claims[0].Value.ValueKind == JsonValueKind.String
                    && claims[0].Value.GetString() is { Length: > 0 and <= 4096 } value
                    && !string.IsNullOrWhiteSpace(value) ? value : throw new FormatException();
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
