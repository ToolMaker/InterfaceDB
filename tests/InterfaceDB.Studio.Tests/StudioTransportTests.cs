// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InterfaceDB.Development.Tests.Networking.Tcp;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Tools.Designer.Workspace;
using InterfaceDB.Tools.Designer.Workspace.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace InterfaceDB.Development.Tests.Tools.Designer;

[TestClass]
public sealed class StudioTransportTests
{
    private sealed class Tokens : IAccessTokenProvider
    {
        public string Token { get; set; } = "";
        public ValueTask<AccessToken> GetAccessTokenAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AccessToken(Token));
    }

    [TestMethod]
    public async Task Tls_KeycloakClientRoles_EnforceDesignDataAndAccountOnEveryRequest()
    {
        const string audience = "studio-api";
        using var certs = new TestCertificates();
        using var key = RSA.Create(2048);
        var tokens = new Tokens();
        string Issue(string subject, params string[] roles)
        {
            var header = Base64UrlEncoder.Encode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "at+jwt", kid = "studio-test" }));
            var claims = new
            {
                iss = Fixture.Issuer, sub = subject, aud = audience, exp = DateTimeOffset.UtcNow.AddMinutes(3).ToUnixTimeSeconds(),
                resource_access = new { console = new { roles } }
            };
            var signed = header + "." + Base64UrlEncoder.Encode(JsonSerializer.SerializeToUtf8Bytes(claims));
            return signed + "." + Base64UrlEncoder.Encode(key.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }
        using var validator = new JwtAccessTokenValidator(new JwtAccessTokenValidatorOptions
        {
            Authorities = [new()
            {
                Id = "studio-test", Issuer = Fixture.Issuer, Audiences = [audience], ClockSkew = TimeSpan.Zero,
                SigningKeys = [new RsaSecurityKey(key.ExportParameters(false)) { KeyId = "studio-test" }]
            }]
        });
        var repo = ReadProbe<IExample>.From(new Example("Alice's example"));
        var snapshot = Guid.NewGuid();
        await using var services = new ServiceCollection().AddInterfaceDbStudio(new()
        {
            RequiredRole = "designer", DataRole = "reader", KeycloakClientId = "console"
        }).AddStudioRepository<IExample>(new("example")
        {
            Fields = ["Name", "Secret"],
            Layers = new()
            {
                SnapshotId = _ => snapshot, AllowRecordCache = true, AllowReportCache = true, Dimensions = ["Name"]
            }
        },
            (_, _) => StudioRepository<IExample>.ForUser(repo, new(Fixture.Issuer, "alice")))
            .BuildServiceProvider(validateScopes: true);
        await using var endpoint = new StudioTcpEndpoint(services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<IStudioAccessPolicy>());
        await using var host = await TcpStoreHost.StartAsync(new()
        {
            ListenEndPoint = new(IPAddress.Loopback, 0), ServerCertificate = certs.Server, Stores = [endpoint.Registration],
            AuthenticationMode = TcpStoreAuthenticationMode.JwtBearer, TokenValidator = validator, AuthorizeIdentity = endpoint.Allows
        });
        var connection = new TcpStoreClientOptions
        {
            Host = "127.0.0.1", Port = host.LocalEndPoint.Port, StoreAlias = endpoint.Registration.Alias,
            Manifest = StudioTcpEndpoint.Manifest, TargetHost = "localhost", ServerCertificateValidation = certs.ValidateServer,
            AuthenticationMode = TcpStoreAuthenticationMode.JwtBearer, TokenProvider = tokens
        };
        var client = new TcpStudioClient(connection);
        tokens.Token = Issue("alice", "application-user");
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => client.GetCatalogueAsync().AsTask());
        tokens.Token = Issue("alice", "designer");
        var design = await client.GetCatalogueAsync();
        Assert.IsFalse(design.Contracts.Single().CanRead);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => client.ReadPageAsync("example", 0).AsTask());
        Assert.IsEmpty(await client.DescribeLayersAsync());
        var viewer = client.WithLayers();
        var group = new GroupQuery("Name", GroupOperation.Count);
        Assert.IsFalse((await viewer.DescribeLayersAsync()).Single().RecordCache);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
            viewer.ReadReportAsync("example", group, CacheRead.Bypass).AsTask());
        tokens.Token = Issue("alice", "designer", "reader");
        var contract = (await client.GetCatalogueAsync()).Contracts.Single();
        Assert.IsTrue(contract.CanRead);
        var page = await client.ReadPageAsync("example", 0);
        Assert.AreEqual("Alice's example", page.Rows.Single().Cells[0].Value);
        Assert.AreEqual("Encrypted", page.Rows.Single().Cells[1].Value);
        Assert.IsFalse(JsonSerializer.Serialize(contract).Contains("private-profile"));
        Assert.AreEqual("Name", (await viewer.DescribeLayersAsync()).Single().Dimensions.Single());
        Assert.AreEqual(StudioReadSource.Miss, (await viewer.ReadRecordsAsync("example", 0, CacheRead.CacheOnly)).Source);
        var result = await viewer.ReadReportAsync("example", group, CacheRead.ReadThrough);
        Assert.AreEqual(StudioReadSource.Repository, result.Source);
        Assert.AreEqual("Alice's example", result.Result!.Rows.Single().Label);
        Assert.AreEqual(1m, result.Result.Total);
        Assert.AreEqual(StudioReadSource.Cache, (await viewer.ReadReportAsync("example", group, CacheRead.CacheOnly)).Source);
        Assert.AreEqual(StudioReadSource.Repository, (await viewer.ReadRecordsAsync("example", 0, CacheRead.ReadThrough)).Source);
        Assert.AreEqual(StudioReadSource.Cache, (await viewer.ReadRecordsAsync("example", 0, CacheRead.ReadThrough)).Source);
        Assert.AreEqual(3, ((ReadProbe<IExample>)repo).Enumerated);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
            viewer.ReadReportAsync("example", new("Secret", GroupOperation.Count), CacheRead.Bypass).AsTask());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => client.ReadPageAsync("other", 0).AsTask());
        var write = await Assert.ThrowsExactlyAsync<RemoteStoreException>(
            () => TcpEncodedEnvelopeStore.ConnectAsync(connection with { RequiredCapabilities = EncodedStoreCapabilities.All }).AsTask());
        Assert.AreEqual(RemoteErrorCode.Unauthorized, write.Code);
        tokens.Token = Issue("bob", "designer", "reader");
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => client.GetCatalogueAsync().AsTask());
        var bob = new TcpStudioClient(connection);
        Assert.IsEmpty((await bob.GetCatalogueAsync()).Contracts);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => bob.ReadPageAsync("example", 0).AsTask());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
            bob.WithLayers().ReadReportAsync("example", group, CacheRead.CacheOnly).AsTask());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
            bob.ReadRecordsAsync("example", 0, CacheRead.CacheOnly).AsTask());
        Assert.AreEqual(3, ((ReadProbe<IExample>)repo).Enumerated);
    }
}
