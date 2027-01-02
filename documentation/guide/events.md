<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# React to a change

[InterfaceDB](../../README.md) › [Getting started](getting-started.md)

Watch A104 move from Packed to Ready. The repository publishes the change after the edit. Your subscriber receives the name of the property that changed.

## Run one subscriber

Save [OrdersEvents.cs](../examples/OrdersEvents.cs) in a **new folder** and run the command below. To edit your own copy of the starter instead, keep the file name `Orders.cs` and use `dotnet run --file Orders.cs` after you make the changes.

```powershell
dotnet run --file OrdersEvents.cs
```

With a fresh File store, the first run prints `Saved one order` and `Status`. On the next run, saving Ready again produces no change event. The example waits for its handler so that the console can exit safely.

## See what changed

In a copy of the starter file, replace the `services.AddRepository` call with this one. It enables notifications for this repository. Ordinary registrations leave them off.

```csharp
services.AddRepository<IOrder>(new OrderOptions(), storagePolicy: StoragePolicy.Default with
{
    RepositoryNotifications = new RepositoryNotificationOptions()
});
```

After the initial insert check, add the subscription directly above `var order = await orders.QueryFirstAsync(...)`. Wait for `Ready` before reading the starting value. In a live view, reconcile overlapping events and reads by identity and revision.

```csharp
var events = provider.GetRequiredService<IRepositoryNotifications<IOrder>>();
using var tracking = events.SubscribeChanged(change =>
{
    Console.WriteLine(string.Join(", ", change.ChangedProperties));
    return ValueTask.CompletedTask;
}, o => o.Number == "A104");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
await tracking.Ready.WaitAsync(timeout.Token);
```

Replace the last `Console.WriteLine` after the lookup with the following lines. The handler receives the saved values and the names of top-level contract properties that changed. A change to an implementation-only property by itself does not trigger `SubscribeChanged`. The filter selects events and grants no permissions.

```csharp
if (order is null) throw new InvalidOperationException("Order A104 was not found");
order.Status = "Ready";
order = await orders.SaveAsync(order);
await tracking.WaitForIdleAsync(timeout.Token);
```

## Decide what should happen if the app closes

For a screen, dispose the subscription when the screen closes. Monitor `Completion` so that a stopped listener can resubscribe and reload. Use `WaitForIdleAsync` outside a callback when draining matters. A Memory write-behind callback can run before a backing store confirms.

For a broker, put the publishing code in an injected handler. The save and the broker send are separate operations. A crash between them can drop the event. If delivery must survive a crash, design a durable handoff and an idempotent consumer before relying on it.

## What would you like to do next?

- [Run two independent views](../orders-demo.md)
- [Handle created and deleted records](../repository-notifications.md#event-and-payload-contract)
- [Inject a local handler](../repository-notifications.md#inject-a-local-handler)
- [Avoid feedback loops](../repository-notifications.md#preventing-notification-feedback-loops)
- [Handle overflow or a failed callback](../repository-notifications.md#lifetime-errors-and-resource-bounds)
- [Refresh a remote screen](connect.md)
- [Measure callback cost](../benchmark-profiles-20261213.md#cost-of-optional-work)

---

[Choose another topic](topics.md) · [Getting started](getting-started.md) · [Compare features](../../README.md#compare-features)
