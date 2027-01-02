#:property PublishAot=false
#:package InterfaceDB@1.0.0-preview.25
#:package Microsoft.Extensions.DependencyInjection@10.0.16
// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Relationships;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Samples.Orders.Link;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        var services = new ServiceCollection();
        services.AddRepository<IOrder>(new StoreOptions<IOrder>("orders"));
        services.AddRepository<ICustomer>(new StoreOptions<ICustomer>("customers"));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        var servicesForRun = scope.ServiceProvider;
        var orders = servicesForRun.GetRequiredKeyedService<IRepository<IOrder>>("orders");
        var customers = servicesForRun.GetRequiredKeyedService<IRepository<ICustomer>>("customers");
        await orders.InitializeAsync();
        await customers.InitializeAsync();
        var buyers = servicesForRun.GetRequiredKeyedService<IRelationship<IOrder, ICustomer, int>>("buyer");

        var customer = await customers.QueryFirstAsync(c => c.Id == 7);
        if (customer is null)
            customer = await customers.SaveAsync(new Customer { Id = 7, Region = "Gauteng" });

        var order = await orders.QueryFirstAsync(o => o.Number == "A104");
        if (order is null)
            order = await orders.SaveAsync(new HomeDelivery { Number = "A104", Status = "Packed", CustomerId = 7 });

        var originalRevision = order.Envelope!.RevisionTimestampUtcMicroseconds;
        await PrintMatchesAsync("Gauteng");
        if (customer.Region == "Gauteng")
        {
            customer.Region = "Western Cape";
            await customers.SaveAsync(customer);
            Console.WriteLine("Updated the customer only");
        }
        await PrintMatchesAsync("Western Cape");

        var stored = await orders.QueryFirstAsync(o => o.Number == "A104");
        if (stored?.Envelope?.RevisionTimestampUtcMicroseconds != originalRevision)
            throw new InvalidOperationException("The order changed unexpectedly.");
        Console.WriteLine("Order revision unchanged");

        async Task PrintMatchesAsync(string region)
        {
            var found = false;
            await foreach (var item in buyers.WhereRelatedAsync(o => o.Status == "Packed", c => c.Region == region))
            {
                found = true;
                Console.WriteLine($"{region} - {item.Number}");
            }
            if (!found) Console.WriteLine($"{region} - no packed orders");
        }
    }
}

[StorageScope(VersionTag = "1.0.0")]
public interface IOrder : IStoredContract<IOrder>
{
    [SearchIndex] string Number { get; set; }
    [SearchIndex] string Status { get; set; }

    [StorageRelationship(typeof(ICustomer), nameof(ICustomer.Id), Name = "buyer")]
    int CustomerId { get; set; }
}

[StorageScope(VersionTag = "1.0.0")]
public interface ICustomer : IStoredContract<ICustomer>
{
    [SearchIndex] int Id { get; set; }
    [SearchIndex] string Region { get; set; }
}

public sealed class HomeDelivery : IOrder
{
    public string Number { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int CustomerId { get; set; }
    public IObjectEnvelope<IOrder>? Envelope { get; private set; }
}

public sealed class Customer : ICustomer
{
    public int Id { get; set; }
    public string Region { get; set; } = string.Empty;
    public IObjectEnvelope<ICustomer>? Envelope { get; private set; }
}

public sealed class StoreOptions<T>(string alias) : IDbContractConfigDto<T> where T : class, IStoredContract<T>
{
    public string ContractName => typeof(T).Name;
    public string EnvelopeDICacheKey => alias;
    public string? DataRoot => Path.GetFullPath(Path.Combine("linked-data", alias));
    public string FileExtension => ".mpk";
    public string? ActiveVersion => "1.0.0";
    public ContractRepositoryType RepositoryType => ContractRepositoryType.FileSystem;
    public StoragePolicy? StoragePolicy => StoragePolicy.Default;
    public string? ImplementationsPath => null;
    public string? ContractPath => null;
    public string? MigrationsPath => null;
}
