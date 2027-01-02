// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Tools.Designer.Workspace.Transport;

/// <summary>Bind a view to one account. Use a short lease per operation or authenticate once with OpenSessionAsync.</summary>
public sealed class TcpStudioClient : IStudioClient, IStudioLayerClient, IAsyncDisposable
{
    private TcpStoreClientOptions? _options;
    private TcpEncodedEnvelopeStore? _lease;
    private string? _scope;
    private bool _layers;

    /// <summary>Only opt in for a Studio host that implements the optional layer operations.</summary>
    public TcpStudioClient WithLayers()
    {
        _layers = true;
        return this;
    }

    public TcpStudioClient(TcpStoreClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.AuthenticationMode == TcpStoreAuthenticationMode.MutualTls || options.RequestedScope is not null)
            throw new ArgumentException("Studio needs an authenticated account. Data scope is selected on the server.");
        _options = options with { Manifest = StudioTcpEndpoint.Manifest, RequiredCapabilities = StudioTcpEndpoint.ReadOnly };
        _scope = options.ExpectedScopeIdentity;
    }

    public static TcpStudioClient ForToken(string host, int port, IAccessTokenProvider tokens,
        string alias = StudioTcpEndpoint.DefaultAlias) => new(new()
        {
            Host = host, Port = port, StoreAlias = alias, Manifest = StudioTcpEndpoint.Manifest,
            AuthenticationMode = TcpStoreAuthenticationMode.JwtBearer, TokenProvider = tokens
        });

    /// <summary>Authenticate once. The dedicated Studio lease is held until disconnect or idle expiry.
    /// This mode keeps no password or credentials provider for subsequent operations.</summary>
    public static ValueTask<TcpStudioClient> SignInAsync(string host, int port, IClientCredentialsProvider credentials,
        string alias = StudioTcpEndpoint.DefaultAlias, CancellationToken cancellationToken = default) => OpenSessionAsync(new()
        {
            Host = host, Port = port, StoreAlias = alias, Manifest = StudioTcpEndpoint.Manifest,
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, CredentialsProvider = credentials
        }, cancellationToken);

    public static async ValueTask<TcpStudioClient> OpenSessionAsync(TcpStoreClientOptions options,
        CancellationToken cancellationToken = default)
    {
        var client = new TcpStudioClient(options);
        var lease = await TcpEncodedEnvelopeStore.ConnectAsync(client._options!, cancellationToken).ConfigureAwait(false);
        if (lease.ScopeIdentity == DataAccessScope.Unrestricted.Identity)
        {
            await lease.DisposeAsync();
            throw new UnauthorizedAccessException();
        }
        client._lease = lease;
        client._options = null;
        return client;
    }

    public async ValueTask<StudioCatalogue> GetCatalogueAsync(CancellationToken cancellationToken = default)
    {
        var catalogue = await FetchAsync("catalogue", StudioWire.Default.StudioCatalogue, cancellationToken).ConfigureAwait(false);
        if (catalogue.ExpiresAt <= DateTimeOffset.UtcNow) throw new UnauthorizedAccessException();
        if (catalogue.Contracts.Any(c => !StudioLimits.ValidAlias(c.Alias)) ||
            catalogue.Contracts.DistinctBy(c => c.Alias, StringComparer.Ordinal).Count() != catalogue.Contracts.Length)
            throw new InvalidDataException("Invalid Studio catalogue.");
        return catalogue;
    }

    public async ValueTask<StudioPage> ReadPageAsync(string alias, int offset, CancellationToken cancellationToken = default)
    {
        if (!StudioLimits.ValidAlias(alias) || !StudioLimits.ValidOffset(offset))
            throw new ArgumentException("Invalid Studio page.");
        var page = await FetchAsync(FormattableString.Invariant($"page/{alias}/{offset}"),
            StudioWire.Default.StudioPage, cancellationToken).ConfigureAwait(false);
        if (page.Alias != alias || page.Offset != offset || page.Rows.Length > StudioLimits.PageSize ||
            (page.NextOffset is { } next && (!StudioLimits.ValidOffset(next) || next != offset + StudioLimits.PageSize)))
            throw new InvalidDataException("Invalid Studio response.");
        return page;
    }

    public async ValueTask<StudioLayerInfo[]> DescribeLayersAsync(CancellationToken token = default)
    {
        if (!_layers) return [];
        var result = await FetchAsync("layers", StudioWire.Default.StudioLayerInfoArray, token).ConfigureAwait(false);
        if (result.Any(l => l is null || !StudioLimits.ValidAlias(l.Alias) || !Enum.IsDefined(l.Mode) ||
            !StudioLayerInfo.ValidDefault(l.DefaultRecordRead, l.RecordCache) ||
            !StudioLayerInfo.ValidDefault(l.DefaultReportRead, l.ReportCache) ||
            (l.MemoryWrites is { } writeMode && !Enum.IsDefined(writeMode)) ||
            (l.ObjectCache is { } cache && !Enum.IsDefined(cache)) || l.LifetimeSeconds is < 1 or > 3600 ||
            l.Dimensions.Length > 64 || l.Measures.Length > 64 || l.Dimensions.Concat(l.Measures).Any(n => !StudioLimits.ValidAlias(n)))
            || result.DistinctBy(l => l.Alias, StringComparer.Ordinal).Count() != result.Length)
            throw new InvalidDataException("Invalid Studio layers.");
        return result;
    }

    public async ValueTask<StudioPageRead> ReadRecordsAsync(string alias, int offset, CacheRead mode, CancellationToken token = default)
    {
        if (!_layers || !StudioLimits.ValidAlias(alias) || !StudioLimits.ValidOffset(offset) || !Enum.IsDefined(mode))
            throw new ArgumentException("Invalid Studio page policy.");
        var result = await FetchAsync(FormattableString.Invariant($"records/{alias}/{offset}/{mode}"),
            StudioWire.Default.StudioPageRead, token).ConfigureAwait(false);
        if (!ValidSource(result.Source, mode, result.Page is not null) || result.Page is { } page &&
            (page.Alias != alias || page.Offset != offset || page.Rows.Length > StudioLimits.PageSize ||
             page.NextOffset is { } next && (!StudioLimits.ValidOffset(next) || next != offset + StudioLimits.PageSize)))
            throw new InvalidDataException("Invalid layered Studio page.");
        return result;
    }

    public async ValueTask<StudioReportRead> ReadReportAsync(string alias, GroupQuery group, CacheRead mode, CancellationToken token = default)
    {
        if (!_layers || !StudioLimits.ValidAlias(alias) || !Enum.IsDefined(mode) || group is null || !StudioLimits.ValidAlias(group.Dimension) ||
            !Enum.IsDefined(group.Operation) || (group.Operation == GroupOperation.Count
                ? group.Measure is not null : !StudioLimits.ValidAlias(group.Measure)))
            throw new ArgumentException("Invalid Studio group.");
        var result = await FetchAsync($"report/{alias}/{group.Dimension}/{group.Operation}/{group.Measure}/{mode}",
            StudioWire.Default.StudioReportRead, token).ConfigureAwait(false);
        if (!ValidSource(result.Source, mode, result.Result is not null) || result.Result is { } report &&
            (report.Rows.Length > 1000 || report.Records is < 0 or > 1_000_000 ||
             report.Rows.Any(r => r is null || r.Records <= 0 || r.Label is { Length: > StudioLimits.MaximumCharacters }) ||
             report.Rows.Sum(r => (long)r.Records) != report.Records))
            throw new InvalidDataException("Invalid Studio report.");
        return result;
    }

    private static bool ValidSource(StudioReadSource source, CacheRead mode, bool hasValue) => source switch
    {
        StudioReadSource.Miss => !hasValue && mode == CacheRead.CacheOnly,
        StudioReadSource.Changed or StudioReadSource.Limit => !hasValue,
        StudioReadSource.Cache => hasValue && mode is CacheRead.ReadThrough or CacheRead.CacheOnly,
        StudioReadSource.Repository => hasValue && mode != CacheRead.CacheOnly,
        _ => false
    };

    private async ValueTask<T> FetchAsync<T>(string key, JsonTypeInfo<T> type, CancellationToken token)
    {
        try
        {
            var lease = Volatile.Read(ref _lease);
            await using var borrowed = lease is null ? await ConnectAsync(token).ConfigureAwait(false) : null;
            var connection = lease ?? borrowed!;
            var initial = Interlocked.CompareExchange(ref _scope, connection.ScopeIdentity, null);
            if (connection.ScopeIdentity == DataAccessScope.Unrestricted.Identity ||
                (initial is not null && initial != connection.ScopeIdentity)) throw new UnauthorizedAccessException();
            var bytes = await connection.GetAsync(key, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (_lease is null && _options is null) throw new UnauthorizedAccessException();
            if (bytes is null || bytes.Length > StudioWire.PayloadLimit) throw new InvalidDataException("Invalid Studio response.");
            return JsonSerializer.Deserialize(bytes, type) ?? throw new InvalidDataException("Invalid Studio response.");
        }
        catch (RemoteStoreException ex) when (ex.Code is RemoteErrorCode.Unauthorized or RemoteErrorCode.AuthenticationExpired
            or RemoteErrorCode.AuthenticationRequired)
        {
            throw new UnauthorizedAccessException();
        }
    }

    private ValueTask<TcpEncodedEnvelopeStore> ConnectAsync(CancellationToken token)
    {
        var options = Volatile.Read(ref _options) ?? throw new UnauthorizedAccessException();
        return TcpEncodedEnvelopeStore.ConnectAsync(options with { ExpectedScopeIdentity = Volatile.Read(ref _scope) }, token);
    }

    public async ValueTask DisposeAsync()
    {
        Volatile.Write(ref _options, null);
        if (Interlocked.Exchange(ref _lease, null) is { } lease)
            await lease.DisposeAsync().ConfigureAwait(false);
    }
}
