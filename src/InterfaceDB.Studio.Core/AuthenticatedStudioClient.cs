// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Tools.Designer.Workspace;

/// <summary>In-process use in a trusted application, with its own provider-validated session.
/// Create a new client for each sign-in. The host must also handle sign-out by disposing the view.</summary>
public sealed class AuthenticatedStudioClient : IStudioClient, IStudioLayerClient, IDisposable
{
    private readonly IStudioHost _host;
    private readonly IAuthenticationProvider _provider;
    private readonly AuthenticatedIdentity _identity;
    private int _disposed;

    private AuthenticatedStudioClient(IStudioHost host, IAuthenticationProvider provider, AuthenticatedIdentity identity)
        => (_host, _provider, _identity) = (host, provider, identity);

    public static async ValueTask<AuthenticatedStudioClient> SignInAsync(IStudioHost host,
        IAuthenticationProvider provider, IClientCredentialsProvider credentials, CancellationToken cancellationToken = default)
    {
        var identity = await provider.AuthenticateAsync(await credentials.GetCredentialsAsync(cancellationToken), cancellationToken);
        var client = new AuthenticatedStudioClient(host, provider, identity);
        await client.VerifyAsync(cancellationToken);
        return client;
    }

    private async ValueTask VerifyAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed) != 0 || !await _provider.IsSessionValidAsync(_identity, token) ||
            Volatile.Read(ref _disposed) != 0) throw new UnauthorizedAccessException();
    }

    public async ValueTask<StudioCatalogue> GetCatalogueAsync(CancellationToken cancellationToken = default)
    {
        await VerifyAsync(cancellationToken);
        var catalogue = _host.GetCatalogue(_identity);
        await VerifyAsync(cancellationToken);
        return catalogue;
    }

    public async ValueTask<StudioPage> ReadPageAsync(string alias, int offset, CancellationToken cancellationToken = default)
    {
        await VerifyAsync(cancellationToken);
        var page = await _host.ReadPageAsync(_identity, alias, offset, cancellationToken);
        await VerifyAsync(cancellationToken);
        return page;
    }

    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

    public async ValueTask<StudioLayerInfo[]> DescribeLayersAsync(CancellationToken token = default)
    {
        await VerifyAsync(token);
        var info = _host is IStudioLayerHost host ? host.DescribeLayers(_identity) : [];
        await VerifyAsync(token);
        return info;
    }

    public async ValueTask<StudioPageRead> ReadRecordsAsync(string alias, int offset, CacheRead mode, CancellationToken token = default)
    {
        await VerifyAsync(token);
        if (_host is not IStudioLayerHost host) throw new NotSupportedException();
        var result = await host.ReadRecordsAsync(_identity, alias, offset, mode, token);
        await VerifyAsync(token);
        return result;
    }

    public async ValueTask<StudioReportRead> ReadReportAsync(string alias, GroupQuery group, CacheRead mode, CancellationToken token = default)
    {
        await VerifyAsync(token);
        if (_host is not IStudioLayerHost host) throw new NotSupportedException();
        var result = await host.ReadReportAsync(_identity, alias, group, mode, token);
        await VerifyAsync(token);
        return result;
    }
}
