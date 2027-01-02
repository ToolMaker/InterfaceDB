<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Choose where the data lives

[InterfaceDB](../../README.md) › [Getting started](getting-started.md)

Keep File for the first example. Choose a provider for each interface when the workload gives you a reason to change it.

| Provider | When it fits | How it stores records |
| --- | --- | --- |
| [File](../getting-started.md) | A local database with individually accessible files. | One record per file in a versioned directory. |
| [SegmentCore](../segment-core-storage-provider.md) | Frequent writes and atomic batches within a store. | An append-only log with checkpoints, recovery and compaction. |
| [Atlas](../atlas-storage-provider.md) | A workload that benefits from independent groups of writes. | Partitions data by physical key prefix across storage groups. |
| [Memory](../memory-repository.md) | The complete working set fits in RAM. | Memory only, write-through to backing stores, or ordered background writes. |

The current source also includes experimental [Titan and Orion](../../src/InterfaceDB.Storage.Blocks/README.md#registration) adapters. Titan uses a single implementation. The [source checklist](../current-source.md#storage-and-delivery) separates those adapters from the published packages.

## Try Memory without a second store

Keep your File folder. Save [OrdersMemory.cs](../examples/OrdersMemory.cs) in a separate folder and run the command below. Only one line in `OrderOptions` changes.

```powershell
dotnet run --file OrdersMemory.cs
```

```csharp
public ContractRepositoryType RepositoryType => ContractRepositoryType.Memory;
```

Run the program twice. Both runs print `Saved one order`. A memory-only repository starts empty in a new process. To keep records between runs, choose a backing store or a persistent provider.

## Match confirmation to the data

| Choice | What a successful save means |
| --- | --- |
| Memory only | The current process can read the change. |
| Write-through | The backing stores confirmed under their configured durability policies. Memory then publishes the change. |
| Write-behind | Memory has the change. The backing writes can still be pending when the process exits. |

## Set a policy per repository

The first example uses `StoragePolicy.Default`, which prioritizes performance. To ask the File provider for durable acknowledgement, replace the `services.AddRepository` line in a fresh copy of the example with the following registration.

```csharp
var policy = StoragePolicy.ForHardwareProfile(StorageHardwareProfile.Portable) with
{
    DurabilityMode = StorageDurabilityMode.Durable
};
services.AddRepository<IOrder>(new OrderOptions(), storagePolicy: policy);
```

Or save [OrdersPolicy.cs](../examples/OrdersPolicy.cs) in a fresh folder. Run `dotnet run --file OrdersPolicy.cs` twice. You should see the same order after the restart. This checks an ordinary reopen. A power interruption requires a separate test.

`Portable`, `LowMemory`, `HighThroughput` and `WindowsNvme` seed different settings. Choose a profile through `ForHardwareProfile`, then override only what you have measured. The roadmap discusses automatic selection.

## Move existing data deliberately

Changing a registration changes which provider the app opens. It does not transfer the old store. Preserve the old files and choose a [migration path](migrate.md) first.

## What would you like to do next?

- [File and durability](../getting-started.md#8-choose-durability-deliberately)
- [Configure storage policies](../configuration.md#storage-policy)
- [Choose a Memory write mode](../memory-repository.md#what-a-successful-save-means)
- [Set up SegmentCore](../segment-core-storage-provider.md)
- [Set up Atlas](../atlas-storage-provider.md)
- [Use two databases for one interface](../configuration.md#multiple-databases-for-one-contract)
- [Choose an index](search.md)
- [Compare cache providers](../../README.md#cache-performance)

---

[Choose another topic](topics.md) · [Getting started](getting-started.md) · [Compare features](../../README.md#compare-features)
