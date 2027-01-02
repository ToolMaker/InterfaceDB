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
using InterfaceDB.Repositories.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Samples.Orders.Events;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        var services = new ServiceCollection();
        services.AddRepository<IOrder>(new OrderOptions(), storagePolicy: StoragePolicy.Default with
        {
            RepositoryNotifications = new RepositoryNotificationOptions()
        });
        await using var provider = services.BuildServiceProvider();
        var orders = provider.GetRequiredService<IRepository<IOrder>>();
        await orders.InitializeAsync();

        if (await orders.QueryFirstAsync(o => o.Number == "A104") is null)
        {
            await orders.SaveAsync(new HomeDelivery { Number = "A104", Status = "Packed" });
            Console.WriteLine("Saved one order");
        }

        var events = provider.GetRequiredService<IRepositoryNotifications<IOrder>>();
        using var tracking = events.SubscribeChanged(change =>
        {
            Console.WriteLine(string.Join(", ", change.ChangedProperties));
            return ValueTask.CompletedTask;
        }, o => o.Number == "A104");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await tracking.Ready.WaitAsync(timeout.Token);

        var order = await orders.QueryFirstAsync(o => o.Number == "A104");
        if (order is null) throw new InvalidOperationException("Order A104 was not found");
        order.Status = "Ready";
        order = await orders.SaveAsync(order);
        await tracking.WaitForIdleAsync(timeout.Token);
    }
}

[StorageScope(VersionTag = "1.0.0")]
public interface IOrder : IStoredContract<IOrder>
{
    [SearchIndex] string Number { get; set; }
    string Status { get; set; }
}

public sealed class HomeDelivery : IOrder
{
    public string Number { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public IObjectEnvelope<IOrder>? Envelope { get; private set; }
}

public sealed class OrderOptions : IDbContractConfigDto<IOrder>
{
    public string ContractName => "Orders";
    public string EnvelopeDICacheKey => ContractName;
    public string? DataRoot => Path.GetFullPath("orders-data");
    public string FileExtension => ".mpk";
    public string? ActiveVersion => "1.0.0";
    public ContractRepositoryType RepositoryType => ContractRepositoryType.FileSystem;
    public StoragePolicy? StoragePolicy => StoragePolicy.Default;
    public string? ImplementationsPath => null;
    public string? ContractPath => null;
    public string? MigrationsPath => null;
}
