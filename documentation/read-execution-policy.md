<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Choosing workers for a read

Start with the hardware profile appropriate to the device. Leave
`StoragePolicy.ReadExecutionPolicy` unset unless measurements on your application
show an advantage. The built-in scheduling already uses the workload size, the
provider's limits, decoder capabilities and processor count. An application can
now reduce the number of workers when independent requests compete for CPU.

## Three separate controls

| Decision | Where it belongs |
| --- | --- |
| How many clients can make progress? | The caller's workload and, on TCP, host capacity and [per-scope admission](tcp-transport.md#short-waits-for-a-busy-scope). Clients sharing a data scope still take exclusive repository leases. |
| How much storage I/O can run at once? | The provider, hardware profile and `MaxReadConcurrency`. These limits protect the storage device. |
| How many workers can help process the current window of results? | A local `IReadExecutionPolicy` within the existing safety limits. A degree of one runs the window serially. |

An application can issue many concurrent calls even if each call uses just one
worker. Conversely, a single query that reads many results can use several workers.
Changing the worker count does not change the on-disk layout, block size, commit
protocol, data scope or transaction isolation.

## Configure at the composition root

```csharp
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Serialization;
using Microsoft.Extensions.DependencyInjection;

// When the application registers one shared storage policy
services.AddSingleton<IReadExecutionPolicy, AdaptiveReadExecutionPolicy>();
services.AddSingleton<StoragePolicy>(sp => StoragePolicy.Default with
{
    ReadExecutionPolicy = sp.GetRequiredService<IReadExecutionPolicy>()
});
```

Pass that policy to the repository's settings when constructing the contract or
client options. Registering the strategy alone does not enable it. If contracts
already have distinct settings, keep them and apply `existingPolicy with
{ ReadExecutionPolicy = strategy }` to the selected contracts. The built-in strategy
is stateless and also available as `AdaptiveReadExecutionPolicy.Instance`.
The strategy is local to the process and ignored by JSON serialization. Configure
the client and host independently. A client cannot install a strategy on a host.

## How the adaptive strategy works

The strategy receives a `ReadWorkload` describing the work kind, item count,
maximum degree, estimated available degree and a high-memory-load flag from
the runtime's most recent GC information. It uses one worker at high memory load.
Otherwise it estimates headroom from processor count, busy thread-pool workers
and existing reservations. A blocked worker can reduce the estimate. These signals
are approximate and do not measure CPU utilization or disk latency.

Opted-in windows in the same process share a nonblocking budget for **extra**
workers. At most `Environment.ProcessorCount - 1` extra workers can be reserved
across them. A caller without a reservation continues serially. The budget does
not limit independent callers, other runtime work or windows using the original
policy. Each reservation ends when the window finishes, including cancellation
and errors. No result is yielded to application code while holding it.

| Eligible work | Guardrails |
| --- | --- |
| Indexed object materialization in SegmentCore, Atlas, Blocks and OrderedTree | Independent decoder and lifecycle required. A window needs at least 192 items and allows at most one worker per 96 items, up to eight. The large-record safeguard still narrows windows after seeing a body over 4 KiB. |
| Indexed culture-sensitive text filtering in the common query layer | Snapshot of 16,384 through 131,072 indexed values. The strategy runs outside the index lock. The original culture-sensitive comparison is preserved. |
| Plain TCP snapshot decoding | The client must already enable `UseParallelSnapshotDecoding` with eligible dependencies. Record projections and key rotation stay on their existing safe paths. Results retain their original order. |
| Plain TCP server search index construction | Set `TcpSearchOptions.MaximumBuildConcurrency` above one to enable parallel construction. It now also respects the contract's read ceiling even with no custom strategy. Unsupported decoders stay serial. |

Custom strategies implement `int SelectDegree(in ReadWorkload workload)`. Use
cheap, thread-safe decisions without I/O or calls back into the repository. The
engine clamps the answer to the safe window and remaining shared budget. A throwing
strategy fails the operation. A specialized strategy can, for example, choose one
worker for text filtering during interactive work. It cannot authorize an unsafe
decoder or change a query predicate.

## Decide with a representative workload

Compare the same records, result sizes, authentication, durability and index
settings with the strategy disabled and enabled. Test both one caller and the
expected peak mix of readers and writers. Record completed operations per second,
95th and 99th percentile latency by operation, CPU time, memory, retries and
correctness after reopen. Keep the original policy if a gain in one case costs
more on the workload that matters. The [network comparison](tcp-comparison-20261225.md)
includes a shared-scope test and a separate read-only experiment.
