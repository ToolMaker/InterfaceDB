<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Link an order to its customer

[InterfaceDB](../../README.md) › [Getting started](getting-started.md) › [Indexes and links](search.md)

Which packed orders belong to customers who live in the Western Cape today? Let the order keep its customer number. Look up the current region in a second repository when you need it.

## 1. Run both stores locally

Save [OrdersLink.cs](../examples/OrdersLink.cs) in a **new folder**. This standalone variation uses two local File repositories in `linked-data`. It adds `CustomerId` to the example order, so it uses fresh data and leaves your earlier `orders-data` alone.

```powershell
dotnet run --file OrdersLink.cs
```

On the first run, customer 7 moves from Gauteng to the Western Cape. The program looks up the same order before and after that move.

```text
Gauteng - A104
Updated the customer only
Western Cape - A104
Order revision unchanged
```

Run the same command again. The next process reads the saved region. It finds no packed order for Gauteng, and the order still belongs to customer 7.

```text
Gauteng - no packed orders
Western Cape - A104
Order revision unchanged
```

## 2. See how the link works

On `IOrder`, the attribute matches `CustomerId` to `ICustomer.Id`. Both are integers. The name `buyer` identifies the relationship in dependency injection.

```csharp
[StorageRelationship(typeof(ICustomer), nameof(ICustomer.Id), Name = "buyer")]
int CustomerId { get; set; }
```

Register each store once. InterfaceDB discovers the link when both local registrations are unambiguous.

```csharp
services.AddRepository<IOrder>(new StoreOptions<IOrder>("orders"));
services.AddRepository<ICustomer>(new StoreOptions<ICustomer>("customers"));
```

The application resolves the relationship in a scope. Use `WhereRelatedAsync` when you want matching orders. The first expression checks the order and the second checks the customer.

```csharp
var buyers = servicesForRun.GetRequiredKeyedService<IRelationship<IOrder, ICustomer, int>>("buyer");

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
```

Call `await PrintMatchesAsync("Western Cape");` to see the result. The example compares the stored order revision before and after the customer edit. It throws if the order changed.

<details>
<summary>Copy the complete file</summary>

```csharp
#:property PublishAot=false
#:package InterfaceDB@1.0.0-preview.25
#:package Microsoft.Extensions.DependencyInjection@10.0.16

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
```

</details>

## 3. Decide how to use it

A normal order lookup returns the order alone. Use `JoinAsync` if you need data from both sides. Customers sharing the same business key can produce multiple matching pairs. Choose a stable customer key and enforce its uniqueness if your application needs a one-to-one match.

The two stores keep their own revisions, permissions and notifications. A screen that depends on both should refresh when either relevant record changes. A relationship grants no additional access. Cross-store joins in this example run locally.

## What would you like to do next?

- [Subscribe to changes](events.md)
- [Use explicit dependency injection for ambiguous stores](../relationships.md#select-the-repositories-explicitly)
- [Join an invoice in SegmentCore to a customer in Atlas](../../samples/InterfaceDB.Relationships)
- [Understand joins and query limits](../relationships.md)
- [Protect account data](security.md)

---

[Choose another topic](topics.md) · [Getting started](getting-started.md) · [Compare features](../../README.md#compare-features)
