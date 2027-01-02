<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Getting started

[InterfaceDB](../../README.md)

Save one order, close the app and read the same order on a second run. Use the .NET 10 SDK and a new, empty folder. The first run restores the packages from your configured NuGet sources. This local example needs no database server, credentials or previous setup.

This example pins **preview.25**. Configure a package source containing the [matching runtime packages](../engine-modules.md#what-to-install). With the local preview bundle, run the copy under `examples/Orders` to pick up its NuGet configuration. For a source checkout, [run the catalogue](source-catalogue.md).

## 1. Get the example

Open [Orders.cs](../examples/Orders.cs) on GitHub and choose **Download raw file** to save it in the new folder. Or open the section below, copy the entire file into `Orders.cs` and keep the first three lines. The two approaches run the same program.

<details>
<summary>Copy the complete Orders.cs file</summary>

```csharp
#:property PublishAot=false
#:package InterfaceDB@1.0.0-preview.25
#:package Microsoft.Extensions.DependencyInjection@10.0.16

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Samples.Orders.Basics;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        var services = new ServiceCollection();
        services.AddRepository<IOrder>(new OrderOptions());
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
```

</details>

## 2. Save your first order

Open a terminal in that folder and run this command.

```powershell
dotnet run --file Orders.cs
```

The first run prints two lines.

```text
Saved one order
A104 is Packed
```

## 3. Read it back

Run the same command again from the same folder.

```powershell
dotnet run --file Orders.cs
```

The second process finds A104 in `orders-data` and skips the insert.

```text
A104 is Packed
```

## The part your application uses

`IOrder` declares the shared fields. `HomeDelivery` is one implementation. Startup supplies a file-backed `IRepository<IOrder>` through dependency injection. This is the part of the example that actually works with the order.

```csharp
if (await orders.QueryFirstAsync(o => o.Number == "A104") is null)
{
    await orders.SaveAsync(new HomeDelivery { Number = "A104", Status = "Packed" });
    Console.WriteLine("Saved one order");
}

var order = await orders.QueryFirstAsync(o => o.Number == "A104");
Console.WriteLine($"{order?.Number} is {order?.Status}");
```

This is a single-caller example. The check before the insert makes the tutorial easy to rerun. It does not enforce unique order numbers for concurrent writers.

<details>
<summary>What the rest of the file does</summary>

The example references `InterfaceDB` 1.0.0-preview.25 and the standard .NET dependency injection package. `[StorageScope]` identifies the contract version. The database maintains the envelope and the revision. `OrderOptions` chooses a local directory and the File provider. The example uses the default performance policy and unencrypted sample data.

The `#:property PublishAot=false` directive keeps this single-file app on the managed path used in the test. If you prefer a project, follow the [project-based setup](../getting-started.md).

</details>

<details>
<summary>If your output is different</summary>

Check `dotnet --version` and use a .NET 10 SDK. Check NuGet connectivity on the first run. If the order already exists, the program prints only the order. If you ran a later example, the status may already be Ready. Start in another empty folder to try the original example again. Keep existing data intact.

</details>

## What would you like to do next?

- **[Edit an order or add a second implementation](orders.md)**
- **[Notify a screen when a record changes](events.md)**
- **[Search faster or link two repositories](search.md)**
- **[Choose storage and caching](storage.md)**
- **[Connect another device](connect.md)**
- **[Add authentication and protect data](security.md)**
- **[Change the model or move an existing store](migrate.md)**
- **[See the data and measure performance](tools.md)**

**Already know what you need?** [Choose another topic](topics.md) or [open the full reference](../README.md).
