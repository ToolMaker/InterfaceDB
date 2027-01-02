// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text.Json;
using System.Text.Json.Serialization;
using InterfaceDB.Development.Samples.Designer;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Tools.Designer.Workspace;
using InterfaceDB.Tools.Designer.Workspace.Transport;

namespace InterfaceDB.Tools.Designer.Native;

internal sealed record ConnectionProfile(string Name, string Host, int Port, string Authentication,
    string? Issuer = null, string? ClientId = null, string Alias = StudioTcpEndpoint.DefaultAlias, bool Layers = false);

internal sealed record StudioSettings(ConnectionProfile[] Profiles);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(StudioSettings))]
internal sealed partial class SettingsContext : JsonSerializerContext;

internal sealed class Workspace(string name, IStudioClient client, IAsyncDisposable owner, bool sample = false) : IAsyncDisposable
{
    public string Name => name;
    public IStudioClient Client => client;
    public bool Sample => sample;
    public ValueTask DisposeAsync() => owner.DisposeAsync();
}

internal interface IWorkspaceFactory
{
    Task<ConnectionProfile[]> ProfilesAsync(CancellationToken token);
    Task<Workspace> SampleAsync(CancellationToken token);
    Task<Workspace> SignInAsync(ConnectionProfile profile, IClientCredentialsProvider? credentials,
        Func<Uri, string, Task> showCode, CancellationToken token);
}

internal sealed class WorkspaceFactory(IStudioDeviceSignIn devices) : IWorkspaceFactory
{
    public async Task<ConnectionProfile[]> ProfilesAsync(CancellationToken token)
    {
        await using var file = await FileSystem.OpenAppPackageFileAsync("studio.json");
        var config = await JsonSerializer.DeserializeAsync(file, SettingsContext.Default.StudioSettings, token)
            ?? throw new InvalidDataException();
        if (config.Profiles.DistinctBy(p => p.Name, StringComparer.Ordinal).Count() != config.Profiles.Length ||
            config.Profiles.Any(p => string.IsNullOrWhiteSpace(p.Name) || Uri.CheckHostName(p.Host) == UriHostNameType.Unknown ||
                p.Port is < 1 or > 65535 || !StudioLimits.ValidAlias(p.Alias) || p.Alias.Contains('.') ||
                p.Authentication is not ("Keycloak" or "Password") ||
                (p.Authentication == "Keycloak" && (string.IsNullOrWhiteSpace(p.ClientId)
                    || !Uri.TryCreate(p.Issuer, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps))))
            throw new InvalidDataException();
        return config.Profiles;
    }

    public async Task<Workspace> SampleAsync(CancellationToken token)
    {
        var directory = Path.Combine(FileSystem.CacheDirectory, "Studio");
        var sample = await Task.Run(() => SampleWorkspace.OpenAsync(directory, token), token);
        return new("Stationery shop", sample.Client, sample, sample: true);
    }

    public async Task<Workspace> SignInAsync(ConnectionProfile profile, IClientCredentialsProvider? credentials,
        Func<Uri, string, Task> showCode, CancellationToken token)
    {
        TcpStudioClient client;
        if (profile.Authentication == "Keycloak")
        {
            var access = await devices.AuthorizeAsync(new(profile.Issuer!), profile.ClientId!, showCode, token);
            client = TcpStudioClient.ForToken(profile.Host, profile.Port, new TokenSource(access), profile.Alias);
        }
        else if (profile.Authentication == "Password" && credentials is not null)
            client = await TcpStudioClient.SignInAsync(profile.Host, profile.Port, credentials, profile.Alias, token);
        else throw new UnauthorizedAccessException();
        if (profile.Layers) client.WithLayers();
        return new(profile.Name, client, client);
    }

    private sealed class TokenSource(AccessToken access) : IAccessTokenProvider
    {
        public ValueTask<AccessToken> GetAccessTokenAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(access);
    }
}

/// <summary>Single-window host. The native close handler and the Razor component share disposal ownership.</summary>
public sealed class WorkspaceLifetime : IAsyncDisposable
{
    private Workspace? _workspace;
    internal Workspace? Current => Volatile.Read(ref _workspace);
    internal void Open(Workspace workspace)
    {
        if (Interlocked.CompareExchange(ref _workspace, workspace, null) is not null)
            throw new InvalidOperationException("Disconnect before opening another workspace.");
    }
    internal async ValueTask CloseAsync()
    {
        if (Interlocked.Exchange(ref _workspace, null) is { } workspace)
            await workspace.DisposeAsync();
    }
    public ValueTask DisposeAsync() => CloseAsync();
}
