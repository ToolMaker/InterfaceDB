using System.Security.Claims;
using System.Security.Cryptography;
using Idb.Authentication;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Cache;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Implementation.Extensions;
using Idb.Libraries.Implementation.Cache;
using Idb.Storage.AtlasCore;
using Idb.Storage.SegmentCore;
using Microsoft.Extensions.DependencyInjection;

namespace Idb.Studio.Sample;

/// <summary>A separate, temporary database with fictional records. Never points at an application store.</summary>
public sealed class SampleWorkspace : IAsyncDisposable
{
    private const string Authority = "studio-sample";
    private static readonly AccountIdentity Owner = new(Authority, "example");
    private readonly string _root;
    private readonly ServiceProvider _services;
    private readonly AsyncServiceScope _scope;
    private readonly SampleKey _key = new();
    private AuthenticatedStudioClient? _client;
    private int _disposed;

    public IStudioClient Client => _client ?? throw new ObjectDisposedException(nameof(SampleWorkspace));

    private SampleWorkspace(string root)
    {
        _root = root;
        var services = new ServiceCollection();
        services.AddInterfaceDbAesGcmEncryption(_key);
        services.AddSegmentCoreRepository(new Store<IOrder>(root, "orders", ContractRepositoryType.SegmentCore));
        services.AddAtlasCoreRepository(new Store<IProduct>(root, "products", ContractRepositoryType.AtlasCore));
        services.AddFileRepository(new Store<IDelivery>(root, "deliveries", ContractRepositoryType.FileSystem));
        services.AddMemoryRepository<ICartItem>("shopping-cart");
        // One writer owns all sample stores. Seal the sample after a successful seed.
        ICacheGeneration snapshots = new CacheGeneration();
        services.AddSingleton(snapshots);
        StudioLayerOptions Layers(string[] dimensions, string[] measures) => new()
        {
            SnapshotId = _ => snapshots.Current, AllowRecordCache = true, AllowReportCache = true,
            Dimensions = dimensions, Measures = measures, LifetimeSeconds = 300
        };
        services.AddInterfaceDbStudio(new() { RequiredRole = "sample-reader" })
            .AddStudioRepository<IOrder>(new("orders")
            {
                Layers = Layers(["Status", "ProductId", "Currency"], ["Total"]),
                Fields = ["Number", "ProductId", "Status", "Total", "Currency", "Items.Description", "Items.Quantity", "Items.Price", "Notes"]
            }, (sp, _) => StudioRepository<IOrder>.ForUser(sp.GetRequiredKeyedService<IRepository<IOrder>>("orders"), Owner))
            .AddSharedStudioRepository<IProduct>(new("products")
            {
                Layers = Layers(["Category", "Name"], ["UnitPrice"]),
                Fields = ["Id", "Name", "Category", "UnitPrice"]
            }, Authority, id => id.GetAccountIdentity() == Owner)
            .AddStudioRepository<IDelivery>(new("deliveries")
            {
                Layers = Layers(["Method", "Destination"], []),
                Fields = ["OrderNumber", "Destination", "Method", "Instructions"]
            }, (sp, _) => StudioRepository<IDelivery>.ForUser(sp.GetRequiredKeyedService<IRepository<IDelivery>>("deliveries"), Owner))
            .AddStudioRepository<ICartItem>(new("shopping-cart")
            {
                Layers = Layers(["Name"], ["Quantity"]),
                Fields = ["ProductId", "Name", "Quantity"]
            }, (sp, _) => StudioRepository<ICartItem>.ForUser(sp.GetRequiredKeyedService<IRepository<ICartItem>>("shopping-cart"), Owner));

        _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        _scope = _services.CreateAsyncScope();
    }

    public static async Task<SampleWorkspace> OpenAsync(string cacheDirectory, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        var folder = Directory.CreateDirectory(Path.GetFullPath(cacheDirectory));
        var root = Path.Combine(folder.FullName, "studio-sample-" + Guid.NewGuid().ToString("N"));
        var workspace = new SampleWorkspace(root);
        try
        {
            await workspace.SeedAsync(token);
            var auth = new SampleSession();
            workspace._client = await AuthenticatedStudioClient.SignInAsync(
                workspace._scope.ServiceProvider.GetRequiredService<IStudioHost>(), auth, auth, token);
            return workspace;
        }
        catch
        {
            await workspace.DisposeAsync();
            throw;
        }
    }

    private async Task SeedAsync(CancellationToken token)
    {
        var provider = _scope.ServiceProvider;
        using var change = provider.GetRequiredService<ICacheGeneration>().BeginChange();
        var products = new Product[]
        {
            new() { Id = 301, Name = "Linen notebook", UnitPrice = 124.50m, Category = "Stationery" },
            new() { Id = 302, Name = "Brass ruler", UnitPrice = 89.00m, Category = "Tools" },
            new() { Id = 303, Name = "Maple pen stand", UnitPrice = 159.90m, Category = "Desk" },
            new() { Id = 304, Name = "Graph paper", UnitPrice = 48.00m, Category = "Stationery" },
            new() { Id = 305, Name = "Canvas pouch", UnitPrice = 179.00m, Category = "Accessories" }
        };
        await provider.GetRequiredKeyedService<IRepository<IProduct>>("products").SaveManyAsync(products, token);
        await provider.GetRequiredKeyedService<IRepository<ICartItem>>("shopping-cart").SaveManyAsync(
            products.Take(3).Select((product, i) => new CartItem
            {
                ProductId = product.Id, Name = product.Name, Quantity = i + 1
            }), token);
        string[] states = ["Confirmed", "Packed", "Delivered", "In transit"];
        var orders = Enumerable.Range(0, 45).Select(i =>
        {
            var product = products[i % products.Length];
            var quantity = i % 3 + 1;
            return new Order
            {
                Number = 10421 + i, ProductId = product.Id, Status = states[i % states.Length],
                Currency = "ZAR", Total = product.UnitPrice * quantity, Notes = "Sample confidential note",
                Items = [new() { Description = product.Name, Quantity = quantity, Price = product.UnitPrice }]
            };
        }).ToArray();
        await provider.GetRequiredKeyedService<IRepository<IOrder>>("orders").SaveManyAsync(orders, token);
        string[] cities = ["Pretoria", "Cape Town", "Durban", "Gqeberha", "Johannesburg"];
        var deliveries = orders.Where(o => o.Status == "Delivered").Select((order, i) => new Delivery
        {
            OrderNumber = order.Number, Destination = cities[i % cities.Length], Method = i % 2 == 0 ? "Courier" : "Pickup",
            Instructions = "Sample private instructions"
        });
        await provider.GetRequiredKeyedService<IRepository<IDelivery>>("deliveries").SaveManyAsync(deliveries, token);
        change.Complete();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _client?.Dispose();
        _client = null;
        try { await _scope.DisposeAsync(); }
        finally
        {
            try { await _services.DisposeAsync(); }
            finally
            {
                _key.Dispose();
                DeleteOwnedDirectory(new DirectoryInfo(_root));
            }
        }
    }

    private static void DeleteOwnedDirectory(DirectoryInfo folder)
    {
        if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
        foreach (var item in folder.EnumerateFileSystemInfos())
        {
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (item is DirectoryInfo directory) DeleteOwnedDirectory(directory);
            else item.Delete();
        }
        if (!folder.EnumerateFileSystemInfos().Any()) folder.Delete();
    }

    private sealed class SampleKey : IKeyProvider, IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        public ReadOnlyMemory<byte> GetCurrentKey() => _key;
        public void Dispose() => CryptographicOperations.ZeroMemory(_key);
    }

    // The sample grants one in-process capability to its own instance only. It accepts no strings from outside.
    private sealed class SampleSession : IAuthenticationProvider, IClientCredentialsProvider
    {
        private readonly AuthenticationCredentials _ticket = new("sample", Guid.NewGuid().ToString("N"));
        private readonly AuthenticatedIdentity _identity = new(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, "sample-reader")], "sample")), DateTimeOffset.UtcNow.AddHours(1),
            Authority, new SecurityIdentity(Owner.Authority, Owner.Subject));
        public bool RequiresDataIsolation => true;
        public ValueTask<AuthenticationCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_ticket);
        public ValueTask<AuthenticatedIdentity> AuthenticateAsync(AuthenticationCredentials credentials, CancellationToken cancellationToken = default)
            => ReferenceEquals(credentials, _ticket) ? ValueTask.FromResult(_identity) : throw new UnauthorizedAccessException();
        public ValueTask<bool> IsSessionValidAsync(AuthenticatedIdentity identity, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ReferenceEquals(identity, _identity) && identity.ExpiresAt > DateTimeOffset.UtcNow);
    }

    private sealed class Store<T>(string root, string alias, ContractRepositoryType provider)
        : IDbContractConfigDto<T> where T : class, IStoredContract<T>
    {
        public string EnvelopeDICacheKey => alias;
        public string ContractName => typeof(T).Name;
        public string FileExtension => ".mpk";
        public string DataRoot => Path.Combine(root, alias);
        public string ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => provider;
        public StoragePolicy StoragePolicy => StoragePolicy.Default with { WatchStorageChanges = false,
            RaiseNotifications = false, EncryptedFieldWrites = EncryptedFieldWriteMode.ContextBound };
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
    }
}
