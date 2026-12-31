#:property PublishAot=false
#:package InterfaceDB@1.0.0-preview.24
#:package Microsoft.Extensions.DependencyInjection@10.0.16

using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Samples.Orders.Policy;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        var services = new ServiceCollection();
        var policy = StoragePolicy.ForHardwareProfile(StorageHardwareProfile.Portable) with
        {
            DurabilityMode = StorageDurabilityMode.Durable
        };
        services.AddRepository<IOrder>(new OrderOptions(), storagePolicy: policy);
        await using var provider = services.BuildServiceProvider();
        var orders = provider.GetRequiredService<IRepository<IOrder>>();
        await orders.InitializeAsync();

        if (await orders.QueryFirstAsync(o => o.Number == "A104") is null)
        {
            await orders.SaveAsync(new HomeDelivery { Number = "A104", Status = "Packed" });
            Console.WriteLine("Saved one order");
        }

        var order = await orders.QueryFirstAsync(o => o.Number == "A104");
        Console.WriteLine($"{order?.Number} is {order?.Status}");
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
