// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net;
using System.Security.Cryptography;
using InterfaceDB.Development.Samples.Designer;
using InterfaceDB.Development.Tests.Networking.Tcp;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Tools.Designer.Workspace;
using InterfaceDB.Tools.Designer.Workspace.Transport;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Tools.Designer;

[TestClass]
public sealed class PasswordSessionTests
{
    private sealed class AccountSource(DatabaseAccount account) : IDatabaseAccountStore
    {
        public DatabaseAccount Account { get; set; } = account;
        public ValueTask<int> CountAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(1);
        public ValueTask<DatabaseAccount?> FindByUsernameAsync(string username, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Account.Username == username ? Account : null);
        public ValueTask<DatabaseAccount?> FindByIdAsync(string id, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Account.Id == id ? Account : null);
        public ValueTask<bool> TryCreateAsync(DatabaseAccount account, int maximumAccounts, bool onlyIfEmpty,
            CancellationToken cancellationToken = default) => throw new AssertFailedException("No account mutations.");
        public ValueTask<bool> TryUpdateAsync(DatabaseAccount account, long expectedSecurityVersion,
            CancellationToken cancellationToken = default) => throw new AssertFailedException("No account mutations.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DatabaseProvider_UsesOneLoginAndRevalidatesDisabledAccount(bool memory)
    {
        using var certificates = new TestCertificates();
        var auth = new LocalAccountOptions
        {
            Authority = "idb-local:studio-test", AccountMode = DatabaseAccountMode.MultipleAccounts,
            CreationMode = AccountCreationMode.Disabled
        };
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var hasher = new Pbkdf2PasswordHasher();
        await using var accounts = new AccountSource(new("alice-id", "alice", hasher.Hash(password), ["viewer"], []));
        using var provider = new LocalAccountAuthenticationProvider(accounts, hasher, new ConfiguredAccountCreationPolicy(auth), auth);
        var store = ReadProbe<IExample>.From(new Example("Test"));
        var registrations = new ServiceCollection().AddInterfaceDbStudio(new() { RequiredRole = "viewer" });
        if (memory)
        {
            var snapshot = Guid.NewGuid();
            // The cart links to a real product store. Only the cart is enrolled in Studio.
            registrations.AddMemoryRepository<IProduct>("products");
            registrations.AddMemoryRepository<ICartItem>("cart");
            registrations.AddStudioRepository<ICartItem>(new("cart")
            {
                Fields = ["Name", "Quantity"],
                Layers = new()
                {
                    SnapshotId = _ => snapshot, AllowRecordCache = true, AllowReportCache = true,
                    Dimensions = ["Name"], Measures = ["Quantity"]
                }
            }, (sp, _) => StudioRepository<ICartItem>.ForUser(
                sp.GetInterfaceDbRepository<ICartItem>("cart"), new(auth.Authority, "alice-id")));
        }
        else
            registrations.AddStudioRepository<IExample>(new("example") { Fields = ["Name"] },
                (_, _) => StudioRepository<IExample>.ForUser(store, new(auth.Authority, "alice-id")));
        await using var services = registrations.BuildServiceProvider(validateScopes: true);
        await using var studio = new StudioTcpEndpoint(services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<IStudioAccessPolicy>());
        await using var host = await TcpStoreHost.StartAsync(new()
        {
            ListenEndPoint = new(IPAddress.Loopback, 0), ServerCertificate = certificates.Server,
            AuthenticationMode = TcpStoreAuthenticationMode.Provider, AuthenticationProvider = provider,
            Stores = [studio.Registration], AuthorizeIdentity = studio.Allows
        });
        var credentialsRequested = 0;
        var login = new UsernamePasswordCredentialsProvider("Alice", _ =>
        {
            credentialsRequested++;
            return ValueTask.FromResult(password);
        });
        await using var client = await TcpStudioClient.OpenSessionAsync(new()
        {
            Host = "127.0.0.1", Port = host.LocalEndPoint.Port, StoreAlias = studio.Registration.Alias,
            TargetHost = "localhost", ServerCertificateValidation = certificates.ValidateServer,
            Manifest = StudioTcpEndpoint.Manifest, AuthenticationMode = TcpStoreAuthenticationMode.Provider,
            CredentialsProvider = login
        });
        password = "";
        var contract = (await client.GetCatalogueAsync()).Contracts.Single();
        Assert.IsTrue(contract.CanRead);
        if (memory)
        {
            Assert.AreEqual("Memory", contract.Storage);
            Assert.IsEmpty((await client.GetCatalogueAsync()).Links);
            var layers = client.WithLayers();
            Assert.AreEqual(MemoryWriteMode.MemoryOnly, (await layers.DescribeLayersAsync()).Single().MemoryWrites);
            var cart = services.GetInterfaceDbRepository<ICartItem>("cart");
            var item = await cart.SaveAsync(new CartItem { ProductId = 8, Name = "Pen", Quantity = 5 });
            var group = new GroupQuery("Name", GroupOperation.Sum, "Quantity");
            Assert.AreEqual(5m, (await layers.ReadReportAsync("cart", group, CacheRead.ReadThrough)).Result!.Total);
            item.Quantity = 8;
            await cart.SaveAsync(item);
            Assert.AreEqual(StudioReadSource.Miss, (await layers.ReadReportAsync("cart", group, CacheRead.CacheOnly)).Source);
            Assert.AreEqual(8m, (await layers.ReadReportAsync("cart", group, CacheRead.ReadThrough)).Result!.Total);
            Assert.AreEqual(StudioReadSource.Cache, (await layers.ReadReportAsync("cart", group, CacheRead.CacheOnly)).Source);
            accounts.Account = accounts.Account with { Disabled = true };
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
                layers.ReadReportAsync("cart", group, CacheRead.CacheOnly).AsTask());
        }
        else
        {
            Assert.AreEqual("Test", (await client.ReadPageAsync("example", 0)).Rows.Single().Cells.Single().Value);
            accounts.Account = accounts.Account with { Disabled = true };
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => client.ReadPageAsync("example", 0).AsTask());
            Assert.AreEqual(1, ((ReadProbe<IExample>)store).Enumerated);
        }
        Assert.AreEqual(1, credentialsRequested);
    }
}
