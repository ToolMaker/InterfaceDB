// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

global using InterfaceDB.Engine.Caching;
global using InterfaceDB.Repositories.Reporting;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Tools.Designer.Workspace.Transport;

/// <summary>One optional read-only registration on the existing authenticated InterfaceDB listener.
/// The server creates a fresh DI scope for every catalogue or data request.</summary>
public sealed class StudioTcpEndpoint : IAccessContextEncodedStore, IDataAccessPolicy
{
    public const string DefaultAlias = "idb-studio-v1";
    public const EncodedStoreCapabilities ReadOnly = EncodedStoreCapabilities.Read | EncodedStoreCapabilities.DurableCommits;
    public static CompatibilityManifest Manifest { get; } = new()
    {
        ApiVersion = "1", StorageEngine = "studio", StorageFormat = "projection-1", EnvelopeFormat = "json-1",
        ContractIdentity = "InterfaceDB.Studio", ContractVersion = "1.0.0", ContractSchemaHash = "catalogue-page-1",
        ImplementationManifestHash = "read-only-1", IndexDefinitionHash = "none"
    };

    private readonly IServiceScopeFactory _scopes;
    private readonly IStudioAccessPolicy _access;
    private readonly SubjectDataAccessPolicy _subject = new(ReadOnly);
    public TcpStoreRegistration Registration { get; }
    public EncodedStoreCapabilities Capabilities => ReadOnly;

    public StudioTcpEndpoint(IServiceScopeFactory scopes, IStudioAccessPolicy access, string alias = DefaultAlias)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentException.ThrowIfNullOrWhiteSpace(alias);
        (_scopes, _access) = (scopes, access);
        Registration = new(alias, Manifest, this) { AccessPolicy = this };
    }

    public bool Allows(AuthenticatedIdentity identity, string alias, EncodedStoreCapabilities capabilities)
        => alias == Registration.Alias && (capabilities & ~ReadOnly) == 0 &&
            capabilities.HasFlag(EncodedStoreCapabilities.Read) && _access.CanOpen(identity);

    public DataAccessScope? Authorize(DataAccessContext context)
        => context.Identity is { } identity && Allows(identity, context.StoreAlias, context.RequiredCapabilities)
            ? _subject.Authorize(context) : null;

    private static RemoteStoreException Denied() => new(RemoteErrorCode.Unauthorized, "Studio access denied.");

    public ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken cancellationToken = default)
        => throw Denied();

    public async ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, DataAccessContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // ScopedEncodedStore prefixes a physical key with its server-derived opaque partition.
        // Do not strip an arbitrary prefix supplied by a caller.
        if (request.Command != EncodedStoreCommand.Get || request.Key is not { } physical ||
            context.Identity is not { } identity || Authorize(context) is not { } subject ||
            !physical.StartsWith(subject.Identity, StringComparison.Ordinal)) throw Denied();
        var key = physical[subject.Identity.Length..];
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var host = scope.ServiceProvider.GetRequiredService<IStudioHost>();
            byte[] payload;
            if (key == "catalogue")
                payload = JsonSerializer.SerializeToUtf8Bytes(host.GetCatalogue(identity), StudioWire.Default.StudioCatalogue);
            else if (key == "layers" && host is IStudioLayerHost metadata)
                payload = JsonSerializer.SerializeToUtf8Bytes(metadata.DescribeLayers(identity), StudioWire.Default.StudioLayerInfoArray);
            else if (key.Split('/') is ["records", var source, var start, var kind] && host is IStudioLayerHost records &&
                     StudioLimits.ValidAlias(source) && int.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                     && StudioLimits.ValidOffset(index) && StudioWire.TryChoice<CacheRead>(kind, out var read) && _access.CanRead(identity))
            {
                var result = await records.ReadRecordsAsync(identity, source, index, read, cancellationToken).ConfigureAwait(false);
                payload = JsonSerializer.SerializeToUtf8Bytes(result, StudioWire.Default.StudioPageRead);
            }
            else if (key.Split('/') is ["report", var name, var dimension, var calculation, var measure, var policy] &&
                     host is IStudioLayerHost reports && StudioLimits.ValidAlias(name) && StudioLimits.ValidAlias(dimension)
                     && (measure == "" || StudioLimits.ValidAlias(measure)) && _access.CanRead(identity)
                     && StudioWire.TryChoice<CacheRead>(policy, out var mode) && StudioWire.TryChoice<GroupOperation>(calculation, out var op))
            {
                var group = new GroupQuery(dimension, op, measure == "" ? null : measure);
                var result = await reports.ReadReportAsync(identity, name, group, mode, cancellationToken).ConfigureAwait(false);
                payload = JsonSerializer.SerializeToUtf8Bytes(result, StudioWire.Default.StudioReportRead);
            }
            else if (key.Split('/') is ["page", var alias, var position] && StudioLimits.ValidAlias(alias) &&
                     int.TryParse(position, NumberStyles.None, CultureInfo.InvariantCulture, out var offset) &&
                     StudioLimits.ValidOffset(offset) && _access.CanRead(identity))
            {
                var page = await host.ReadPageAsync(identity, alias, offset, cancellationToken).ConfigureAwait(false);
                payload = JsonSerializer.SerializeToUtf8Bytes(page, StudioWire.Default.StudioPage);
            }
            else throw Denied();
            cancellationToken.ThrowIfCancellationRequested();
            if (payload.Length > StudioWire.PayloadLimit)
                throw new EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded, "Studio response too large.");
            return new() { Found = true, Payload = payload };
        }
        catch (UnauthorizedAccessException) { throw Denied(); }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

[JsonSourceGenerationOptions(MaxDepth = 32, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(StudioCatalogue))]
[JsonSerializable(typeof(StudioPage))]
[JsonSerializable(typeof(StudioLayerInfo[]))]
[JsonSerializable(typeof(StudioPageRead))]
[JsonSerializable(typeof(StudioReportRead))]
internal sealed partial class StudioWire : JsonSerializerContext
{
    internal const int PayloadLimit = 1024 * 1024;
    internal static bool TryChoice<T>(string text, out T value) where T : struct, Enum =>
        Enum.TryParse(text, false, out value) && Enum.IsDefined(value) && text == value.ToString();
}
