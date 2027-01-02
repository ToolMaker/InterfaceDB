<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# One order service, two subscribers

[InterfaceDB](../README.md) › [Getting started](guide/getting-started.md) › [Notifications](guide/events.md)

A tracker for order A104 and an operations board observe the same repository. One service makes the writes. Each screen owns a subscription. The handlers in this console example record messages so you can verify exactly what each screen would receive.

## Run it

Save [OrdersViews.cs](examples/OrdersViews.cs) in an empty folder and use the .NET 10 SDK. The first command requires a fresh `demo-orders` folder name. The second process reopens the same store without writing new orders.

```powershell
dotnet run --file OrdersViews.cs -- demo-orders
dotnet run --file OrdersViews.cs -- demo-orders --read
```

## What each subscriber sees

| Action | Tracker for A104 | Operations board |
| --- | --- | --- |
| Insert two orders | No edit notification | No edit notification |
| A104 becomes Ready | A104 · Status | A104 · Status |
| B205 becomes Ready | No matching event | B205 · Status |
| Save B205 again unchanged | No matching event | No changed field |
| Close the tracker and dispatch A104 | Detached | A104 · Status |

## Where the subscriptions belong

The example injects an `IRepository<IOrder>`, an `IRepositoryNotifications<IOrder>` and two scoped implementations of `IOrderView`. Each implements `INotificationHandler<RepositoryChange<IOrder>>`. The same handler implementation can be used twice because each registration has independent state.

```csharp
using var tracking = events.SubscribeChanged(tracker, o => o.Number == "A104");
using var operations = events.SubscribeChanged(dashboard, _ => true);
await Task.WhenAll(tracking.Ready, operations.Ready).WaitAsync(timeout.Token);
```

Use `SubscribeCreated` or `SubscribeDeleted` for other changes. Filters evaluate business fields. Order number A104 is unique in this sample. The filter alone does not guarantee uniqueness or authorization. UI code should dispatch onto its own thread and check the active account.

## Output from the two processes

```text
Tracking · A104=Ready[Status]
Operations · A104=Ready[Status], B205=Ready[Status]
Closed tracker · A104=Ready[Status]
Still subscribed · A104=Ready[Status], B205=Ready[Status], A104=Dispatched[Status]
Query · North, T76
Reopened · North, T76
```

The home delivery retained its tracking code T76. The store pickup retained the collection point North. The query checks both results again after reopening. The program sorts the two output strings to make the check deterministic.

<details>
<summary>Copy the complete file</summary>

```csharp
#:property PublishAot=false
#:package InterfaceDB@1.0.0-preview.24
#:package Microsoft.Extensions.DependencyInjection@10.0.16

using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.PubSub;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Extensions;
using Microsoft.Extensions.DependencyInjection;

if (args.Length is < 1 or > 2 || (args.Length == 2 && args[1] != "--read"))
    throw new ArgumentException("Pass a new folder for the demo, or an existing demo folder with --read.");

string root = Path.GetFullPath(args[0]);
bool reopen = args.Length == 2;
if (reopen != Directory.Exists(root) || File.Exists(root))
    throw new InvalidOperationException("Start in a new folder. Use --read to reopen a previous run.");

var services = new ServiceCollection();
var policy = StoragePolicy.Default with
{
    RepositoryNotifications = new RepositoryNotificationOptions()
};
services.AddRepository<IOrder>(new OrderOptions(root), storagePolicy: policy);
services.AddKeyedScoped<IOrderView, OrderView>("tracking");
services.AddKeyedScoped<IOrderView, OrderView>("operations");
services.AddScoped<OrderExample>();

await using var provider = services.BuildServiceProvider(validateScopes: true);
await using var scope = provider.CreateAsyncScope();
var demo = scope.ServiceProvider.GetRequiredService<OrderExample>();
await demo.RunAsync(reopen);

public sealed class OrderExample(
    IRepository<IOrder> orders,
    IRepositoryNotifications<IOrder> events,
    [FromKeyedServices("tracking")] IOrderView tracker,
    [FromKeyedServices("operations")] IOrderView dashboard)
{
    public async Task RunAsync(bool reopen)
    {
        await orders.InitializeAsync();
        if (!reopen) await ExerciseAsync();

        var results = new List<string>();
        await foreach (var order in orders.SearchManyAsync(
            o => o.Status == "Ready" || o.Status == "Dispatched"))
        {
            results.Add(order switch
            {
                HomeDelivery delivery => delivery.TrackingCode,
                StorePickup pickup => pickup.CollectionPoint,
                _ => throw new InvalidOperationException("Unexpected implementation")
            });
        }
        Check(reopen ? "Reopened" : "Query",
            string.Join(", ", results.Order(StringComparer.Ordinal)), "North, T76");
    }

    private async Task ExerciseAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var tracking = events.SubscribeChanged(tracker, o => o.Number == "A104");
        using var operations = events.SubscribeChanged(dashboard, _ => true);
        await Task.WhenAll(tracking.Ready, operations.Ready).WaitAsync(timeout.Token);

        var order = await orders.SaveAsync(new HomeDelivery
        {
            Number = "A104", Status = "Packed", TrackingCode = "T76"
        });
        order.Status = "Ready";
        order = await orders.SaveAsync(order);

        var pickup = await orders.SaveAsync(new StorePickup
        {
            Number = "B205", Status = "Packed", CollectionPoint = "North"
        });
        pickup.Status = "Ready";
        pickup = await orders.SaveAsync(pickup);
        await orders.SaveAsync(pickup); // No contract change.

        await tracking.WaitForIdleAsync(timeout.Token);
        await operations.WaitForIdleAsync(timeout.Token);
        Check("Tracking", tracker.Seen, "A104=Ready[Status]");
        Check("Operations", dashboard.Seen, "A104=Ready[Status], B205=Ready[Status]");

        tracking.Dispose();
        order.Status = "Dispatched";
        order = await orders.SaveAsync(order);
        await operations.WaitForIdleAsync(timeout.Token);
        Check("Closed tracker", tracker.Seen, "A104=Ready[Status]");
        Check("Still subscribed", dashboard.Seen,
            "A104=Ready[Status], B205=Ready[Status], A104=Dispatched[Status]");
    }

    private static void Check(string label, string actual, string expected)
    {
        if (actual != expected)
            throw new InvalidOperationException($"{label} received {actual} instead of {expected}");
        Console.WriteLine($"{label} · {actual}");
    }
}

[StorageScope(VersionTag = "1.0.0")]
public interface IOrder : IStoredContract<IOrder>
{
    [SearchIndex(SearchIndexMode.Exact)]
    string Number { get; set; }

    [SearchIndex]
    string Status { get; set; }
}

public sealed class HomeDelivery : IOrder
{
    public string Number { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string TrackingCode { get; set; } = string.Empty;
    public IObjectEnvelope<IOrder>? Envelope { get; private set; }
}

public sealed class StorePickup : IOrder
{
    public string Number { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string CollectionPoint { get; set; } = string.Empty;
    public IObjectEnvelope<IOrder>? Envelope { get; private set; }
}

public interface IOrderView : INotificationHandler<RepositoryChange<IOrder>>
{
    string Seen { get; }
}

public sealed class OrderView : IOrderView
{
    private readonly List<string> _seen = new();
    public string Seen => string.Join(", ", _seen);

    public ValueTask HandleAsync(RepositoryChange<IOrder> change, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var fields = string.Join(", ", change.ChangedProperties);
        _seen.Add($"{change.Entity.Number}={change.Entity.Status}[{fields}]");
        return ValueTask.CompletedTask;
    }
}

public sealed class OrderOptions(string root) : IDbContractConfigDto<IOrder>
{
    public string EnvelopeDICacheKey { get; } = "Orders";
    public string ContractName { get; } = "Orders";
    public string FileExtension { get; } = ".mpk";
    public string? DataRoot { get; } = root;
    public string? ActiveVersion { get; } = "1.0.0";
    public ContractRepositoryType RepositoryType { get; } = ContractRepositoryType.FileSystem;
    public StoragePolicy? StoragePolicy { get; } = StoragePolicy.Default;
    public StorageObjectCardinality ObjectCardinality { get; } = StorageObjectCardinality.Multiple;
    public string? ImplementationsPath { get; } = null;
    public string? ContractPath { get; } = null;
    public string? MigrationsPath { get; } = null;
}
```

</details>

## What would you like to do next?

- [Choose a second storage provider](guide/storage.md)
- [Send a remote update signal](guide/connect.md)
- [Handle a detached subscription](repository-notifications.md#lifetime-errors-and-resource-bounds)
- [Check the cost of subscribers](benchmark-profiles-20261213.md#cost-of-optional-work)
