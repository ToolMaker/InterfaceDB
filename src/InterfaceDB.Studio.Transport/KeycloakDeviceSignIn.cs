// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using System.Text.Json;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Tools.Designer.Workspace.Transport;

public interface IStudioDeviceSignIn
{
    Task<AccessToken> AuthorizeAsync(Uri issuer, string publicClientId, Func<Uri, string, Task> showCode,
        CancellationToken cancellationToken = default);
}

/// <summary>Keycloak public-client device authorization. No client secret, WebView login or persisted refresh token.</summary>
public sealed class KeycloakDeviceSignIn : IStudioDeviceSignIn, IDisposable
{
    private readonly HttpClient _http;

    public KeycloakDeviceSignIn() : this(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { }

    internal KeycloakDeviceSignIn(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 64 * 1024 };
    }

    public async Task<AccessToken> AuthorizeAsync(Uri issuer, string publicClientId,
        Func<Uri, string, Task> showCode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(showCode);
        if (!IsHttps(issuer) || string.IsNullOrWhiteSpace(publicClientId) || publicClientId.Length > 256)
            throw new ArgumentException("Configure a trusted HTTPS Keycloak realm and a public client.");
        var endpoints = issuer.AbsoluteUri.TrimEnd('/') + "/protocol/openid-connect/";
        using var approval = await PostAsync(endpoints + "auth/device",
            new() { ["client_id"] = publicClientId, ["scope"] = "openid" }, cancellationToken);
        var response = approval.RootElement;
        var userCode = Required(response, "user_code", 64);
        var deviceCode = Required(response, "device_code", 4096);
        if (!Uri.TryCreate(Required(response, "verification_uri", 2048), UriKind.Absolute, out var verification)
            || !IsHttps(verification) || verification.Host != issuer.Host || verification.Port != issuer.Port)
            throw new UnauthorizedAccessException();
        var lifetime = response.GetProperty("expires_in").GetInt32();
        var interval = response.TryGetProperty("interval", out var seconds) ? seconds.GetInt32() : 5;
        if (lifetime <= 0 || interval is < 1 or > 600) throw new UnauthorizedAccessException();
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        pending.CancelAfter(TimeSpan.FromSeconds(Math.Min(lifetime, 900)));
        await showCode(verification, userCode).WaitAsync(pending.Token);
        while (true)
        {
            // Only the temporary OAuth approval request uses the provider's polling interval (RFC 8628).
            await Task.Delay(TimeSpan.FromSeconds(interval), pending.Token);
            using var grant = await PostAsync(endpoints + "token", new()
            {
                ["client_id"] = publicClientId,
                ["device_code"] = deviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
            }, pending.Token);
            var result = grant.RootElement;
            if (!result.TryGetProperty("error", out var error))
            {
                if (!string.Equals(Required(result, "token_type", 32), "Bearer", StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException();
                return new(Required(result, "access_token", 16 * 1024));
            }
            switch (error.GetString())
            {
                case "authorization_pending": continue;
                case "slow_down": interval += 5; continue;
                default: throw new UnauthorizedAccessException();
            }
        }
    }

    private static bool IsHttps(Uri address) => address is { IsAbsoluteUri: true } && address.Scheme == Uri.UriSchemeHttps &&
        address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0;

    private static string Required(JsonElement element, string name, int max) =>
        element.GetProperty(name).GetString() is { Length: > 0 } text && text.Length <= max && !text.Any(char.IsControl)
            ? text : throw new UnauthorizedAccessException();

    private async Task<JsonDocument> PostAsync(string url, Dictionary<string, string> body, CancellationToken token)
    {
        using var content = new FormUrlEncodedContent(body);
        using var response = await _http.PostAsync(url, content, token);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.BadRequest))
            throw new UnauthorizedAccessException();
        var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token),
            new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
        if (document.RootElement.ValueKind == JsonValueKind.Object &&
            (response.IsSuccessStatusCode || document.RootElement.TryGetProperty("error", out _))) return document;
        document.Dispose();
        throw new UnauthorizedAccessException();
    }

    public void Dispose() => _http.Dispose();
}
