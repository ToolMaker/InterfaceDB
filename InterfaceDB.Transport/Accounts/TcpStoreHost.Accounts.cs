// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net.Security;
using System.Security.Authentication;
using System.Text.Json;
using InterfaceDB.Networking.Tcp.Accounts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Networking.Tcp;

public sealed partial class TcpStoreHost
{
    private ValueTask<AuthenticatedIdentity> AuthenticateClientAsync(AuthenticationCredentials credentials,
        System.Net.IPAddress? address, CancellationToken token)
        => _authentication is IClientAddressAuthentication scoped
            ? scoped.AuthenticateFromAsync(credentials, address, token)
            : _authentication!.AuthenticateAsync(credentials, token);

    private async Task ServeAccountCreationAsync(SslStream stream, WireMessage message, System.Net.IPAddress? address, CancellationToken token)
    {
        var error = RemoteErrorCode.Unauthorized;
        EncodedStoreResponse? response = null;
        bool invokedManager = false;
        try
        {
            if (_options.AuthenticationMode != TcpStoreAuthenticationMode.Provider || message.AuthenticationMode != TcpStoreAuthenticationMode.Provider
                || _options.AccountManager is null || _authentication is null) throw new UnauthorizedAccessException();
            if (message.CorrelationId != 1 || message.StoreAlias is not null || message.Manifest is not null || message.Limits is not null
                || message.Capabilities != 0 || message.Response is not null || message.Error != 0 || message.TimeoutMilliseconds != 0
                || message.RequestedScope is not null || message.ScopeIdentity is not null
                || message.Request is not { Command: EncodedStoreCommand.Put, Key: "create", Payload: { Length: > 0 and <= 8192 },
                    Keys: null, Mutations: null, AfterKey: null, PageSize: 0 })
                throw new ArgumentException("Invalid account request.");
            var requested = JsonSerializer.Deserialize<PasswordLogin>(message.Request.Payload) ?? throw new ArgumentException();
            _ = AccountCredentialValidation.NormalizeUsername(requested.Username);
            AccountCredentialValidation.ValidatePassword(requested.Password);
            AuthenticatedIdentity? actor = null;
            if (message.AccessToken is not null)
            {
                actor = await AuthenticateClientAsync(ProviderAuthenticationWire.Decode(message.AccessToken), address, token).ConfigureAwait(false);
                if (!await SessionValidAsync(actor, token).ConfigureAwait(false)) throw new UnauthorizedAccessException();
            }
            invokedManager = true;
            var account = _options.AccountManager is IClientAddressRegistration scoped
                ? await scoped.CreateFromAsync(requested.Username, requested.Password, actor, address, token).ConfigureAwait(false)
                : await _options.AccountManager.CreateAsync(requested.Username, requested.Password, actor, token).ConfigureAwait(false);
            response = new() { Payload = JsonSerializer.SerializeToUtf8Bytes(account) };
            error = RemoteErrorCode.None;
        }
        catch (UnauthorizedAccessException) { error = RemoteErrorCode.Unauthorized; }
        catch (AuthenticationBusyException) { error = RemoteErrorCode.Busy; }
        catch (Exception exception) when (!invokedManager && exception is ArgumentException or JsonException)
        { error = RemoteErrorCode.InvalidRequest; }
        catch (AccountCreationRejectedException) { error = RemoteErrorCode.InvalidRequest; }
        catch (AccountStoreCapacityException) { error = RemoteErrorCode.LimitExceeded; }
        catch
        {
            error = invokedManager ? RemoteErrorCode.OutcomeUnknown : RemoteErrorCode.Unauthorized;
            Report(new AuthenticationException("Account management failed."));
        }
        // No aliases, payloads, credential records or underlying exceptions are disclosed.
        await TransportFrameCodec.WriteAsync(stream, new() { Kind = WireMessageKind.AccountResult, CorrelationId = 1,
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, Error = error, Response = response }, _options.Limits, token).ConfigureAwait(false);
    }
}
