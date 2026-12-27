# What would you like to do?

[InterfaceDB](../../README.md) › [Getting started](getting-started.md)

New here? Start with [one local save and read](getting-started.md). Each path below starts from that first order. Open only the part you need.

## Choose a task

- **[Edit an order or add a second implementation](orders.md)** — Try one edit, see why the saved revision matters, or add store pickup.
- **[Notify a screen when a record changes](events.md)** — Follow one order or subscribe to every order in the repository.
- **[Search faster or link two repositories](search.md)** — Start with the order number. Add a relationship when you need a customer.
- **[Choose storage and caching](storage.md)** — Keep files, switch to Memory or evaluate SegmentCore and Atlas.
- **[Connect another device](connect.md)** — Choose a live TCP connection, an offline copy or peer delivery.
- **[Add authentication and protect data](security.md)** — Start with JWT and Keycloak, username and password, account isolation or encryption.
- **[Change the model or move an existing store](migrate.md)** — Choose contract versioning, provider migration or key rotation.
- **[See the data and measure performance](tools.md)** — Inspect interfaces, create a group, trace a query or compare databases.

<details>
<summary>Try a complete program</summary>

Pick one file, save it in its own empty folder and run the matching command with the .NET 10 SDK. You can try each file independently. The first run needs NuGet access.

| Task | File | Command |
| --- | --- | --- |
| [Save your first order](getting-started.md) | [Orders.cs](../examples/Orders.cs) | `dotnet run --file Orders.cs` |
| [Change its status](orders.md) | [OrdersEdit.cs](../examples/OrdersEdit.cs) | `dotnet run --file OrdersEdit.cs` |
| [Use two implementations](orders.md) | [OrdersTypes.cs](../examples/OrdersTypes.cs) | `dotnet run --file OrdersTypes.cs` |
| [Listen for changes](events.md) | [OrdersEvents.cs](../examples/OrdersEvents.cs) | `dotnet run --file OrdersEvents.cs` |
| [Run two subscribers](../orders-demo.md) | [OrdersViews.cs](../examples/OrdersViews.cs) | `dotnet run --file OrdersViews.cs -- demo-orders` |
| [Index the number](search.md) | [OrdersIndex.cs](../examples/OrdersIndex.cs) | `dotnet run --file OrdersIndex.cs` |
| [Link the customer](links.md) | [OrdersLink.cs](../examples/OrdersLink.cs) | `dotnet run --file OrdersLink.cs` |
| [Start in memory](storage.md) | [OrdersMemory.cs](../examples/OrdersMemory.cs) | `dotnet run --file OrdersMemory.cs` |
| [Use durable File writes](storage.md) | [OrdersPolicy.cs](../examples/OrdersPolicy.cs) | `dotnet run --file OrdersPolicy.cs` |

Run the same command again to check a restart. For `OrdersViews.cs`, the second command is `dotnet run --file OrdersViews.cs -- demo-orders --read`.

</details>

## Try two repositories

[Link a customer to an order and query by region](links.md)

## Go straight to sign-in or protection

- [JWT and Keycloak](jwt.md)
- [Username and password](password.md)
- [Private, family and tenant data](scope.md)
- [Encryption and keys](encryption.md)

## Existing applications

[Preview.24 upgrade](../preview24-release-notes.md) · [Storage corrections](../storage-correctness-upgrade.md) · [Published package checks](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview24-validation.md) · [Preview history](../preview-history.md)

## Find a reference

[All documentation](../README.md) · [Architecture](../architecture.md) · [Telemetry](../telemetry.md) · [Roadmap](../roadmaps.md) · [Performance archive](../performance-archive.md)
