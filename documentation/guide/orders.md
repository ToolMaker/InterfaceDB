<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Work with the order you saved

[InterfaceDB](../../README.md) › [Getting started](getting-started.md)

Use a copy of `Orders.cs` from Getting started. Run each variation in its own folder so the first order starts at Packed.

In preview.25, [choose between a repository save and a tracked edit](../current-source.md#pick-the-write-operation). `order.IsChanged`, `PersistChangesAsync` and `RejectChangesAsync` support tracked editing. The example below uses an explicit repository save.

## Change one status

Keep the line that reads A104 into `order`. Replace the last `Console.WriteLine` after it with this code.

```csharp
if (order is null) throw new InvalidOperationException("Order A104 was not found");
order.Status = "Ready";
order = await orders.SaveAsync(order);
Console.WriteLine(order.Status);
```

Run `dotnet run --file Orders.cs`. In a new folder you’ll see `Saved one order` and then `Ready`. If A104 was already saved, you’ll see only `Ready`.

Keep the value returned by `SaveAsync` for your next edit. It carries the latest revision. If another editor saved first, reload and decide how to combine the two changes.

To try the complete version, save [OrdersEdit.cs](../examples/OrdersEdit.cs) in its own folder and run `dotnet run --file OrdersEdit.cs`.

## Add a second implementation

A store pickup has a collection point. The interface still only needs `Number` and `Status`. An application can search by status without knowing how each order will be fulfilled.

```csharp
public sealed class StorePickup : IOrder
{
    public string Number { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string CollectionPoint { get; set; } = string.Empty;
    public IObjectEnvelope<IOrder>? Envelope { get; private set; }
}
```

Save [OrdersTypes.cs](../examples/OrdersTypes.cs) in a new folder. Run `dotnet run --file OrdersTypes.cs` twice. The first run also prints `Saved one order`. On both runs the query returns two types of order. The two lines can appear in either order.

```text
A104 HomeDelivery
B205 StorePickup
```

<details>
<summary>How does one query pick up both types?</summary>

Both classes implement `IOrder`. The query reads the shared `Status`. The final line prints each concrete type.

```csharp
if (await orders.QueryFirstAsync(o => o.Number == "B205") is null)
{
    await orders.SaveAsync(new StorePickup
    {
        Number = "B205", Status = "Packed", CollectionPoint = "North"
    });
}

await foreach (var item in orders.QueryManyAsync(o => o.Status == "Packed"))
{
    Console.WriteLine($"{item.Number} {item.GetType().Name}");
}
```

</details>

This sample keeps both implementations alongside the interface. When they live in different assemblies, [register the allowed types](../configuration.md#stored-runtime-types) explicitly.

## What would you like to do next?

- [Watch an edit](events.md)
- [Index the order number](search.md)
- [Use revision checks](../envelope-revisions.md)
- [Compare retained versions](../retained-editing.md)
- [Resolve conflicts](../conflict-resolution.md)
- [Understand serialization options](../serializer-configuration.md)

---

[Choose another topic](topics.md) · [Getting started](getting-started.md) · [Compare features](../../README.md#compare-features)
