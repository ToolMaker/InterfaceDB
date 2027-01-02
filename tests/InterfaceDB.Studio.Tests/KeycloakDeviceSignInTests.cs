// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using System.Text;
using InterfaceDB.Tools.Designer.Workspace.Transport;

namespace InterfaceDB.Development.Tests.Tools.Designer;

[TestClass]
public sealed class KeycloakDeviceSignInTests
{
    private static readonly Uri Realm = new(Fixture.Issuer);
    private const string Challenge = """
        {"user_code":"TEST-42","device_code":"device-value","expires_in":40,"interval":1,
         "verification_uri":"https://identity.example.test/realms/studio/device"}
        """;

    private sealed class Server(params (HttpStatusCode Status, string Body)[] sequence) : HttpMessageHandler
    {
        public List<(Uri Url, string Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            var reply = sequence[Calls.Count];
            Calls.Add((request.RequestUri!, await request.Content!.ReadAsStringAsync(token)));
            return new HttpResponseMessage(reply.Status)
            {
                Content = new StringContent(reply.Body, Encoding.UTF8, "application/json")
            };
        }
    }

    [TestMethod]
    public async Task Approval_UsesPublicClient_AndOnlyReturnsAccessToken()
    {
        var server = new Server((HttpStatusCode.OK, Challenge),
            (HttpStatusCode.BadRequest, """{"error":"authorization_pending"}"""),
            (HttpStatusCode.OK, """{"access_token":"example-access","token_type":"Bearer","refresh_token":"private"}"""));
        using var signIn = new KeycloakDeviceSignIn(server);
        var opened = 0;
        var access = await signIn.AuthorizeAsync(Realm, "studio", (uri, code) =>
        {
            opened++;
            Assert.AreEqual("TEST-42", code);
            Assert.AreEqual(Fixture.Issuer + "/device", uri.ToString());
            return Task.CompletedTask;
        });
        Assert.AreEqual(1, opened);
        Assert.AreEqual("example-access", access.Value);
        Assert.DoesNotContain(access.Value, access.ToString());
        Assert.AreEqual(3, server.Calls.Count);
        Assert.AreEqual(Fixture.Issuer + "/protocol/openid-connect/auth/device", server.Calls[0].Url.ToString());
        foreach (var call in server.Calls.Skip(1))
        {
            Assert.AreEqual(Fixture.Issuer + "/protocol/openid-connect/token", call.Url.ToString());
            Assert.Contains("device_code=device-value", call.Body);
            Assert.DoesNotContain("client_secret", call.Body);
            Assert.DoesNotContain("TEST-42", call.Body);
        }
    }

    [TestMethod]
    public async Task Approval_RejectsUntrustedDestinationsAndRedirects_BeforeShowingAnyCode()
    {
        foreach (var reply in new[]
        {
            (HttpStatusCode.OK, Challenge.Replace("identity.example.test", "different.example.test")),
            (HttpStatusCode.OK, Challenge.Replace("https://", "http://")),
            (HttpStatusCode.Redirect, Challenge),
            (HttpStatusCode.OK, Challenge.Replace("expires_in\":40", "expires_in\":0"))
        })
        {
            var server = new Server(reply);
            using var signIn = new KeycloakDeviceSignIn(server);
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => signIn.AuthorizeAsync(Realm, "studio",
                (_, _) => throw new AssertFailedException("Rejected approval was presented.")));
            Assert.AreEqual(1, server.Calls.Count);
        }
    }

    [TestMethod]
    public async Task CancellingApprovalStopsTheTokenExchange()
    {
        var server = new Server((HttpStatusCode.OK, Challenge));
        using var signIn = new KeycloakDeviceSignIn(server);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(() => signIn.AuthorizeAsync(Realm, "studio", (_, _) =>
        {
            cancel.Cancel();
            return Task.CompletedTask;
        }, cancel.Token));
        Assert.AreEqual(1, server.Calls.Count);
    }
}
