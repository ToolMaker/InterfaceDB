<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Resident storage experiments

These opt-in layouts live in the non-packable experimental storage project. They use the same exclusive durable journal as the corresponding Titan or Orion repository. They do not introduce a new file format, protocol, contract type, serializer or dependency on a third-party database.

| Layout | What stays in the committed directory | Use when |
| --- | --- | --- |
| Fully resident | Every encoded payload and key | A frequently read, bounded dataset fits in memory and a full load at open is acceptable |
| Inline | All keys and lengths, plus encoded values up to a chosen threshold | Most reads target small values and the occasional large value can use a physical read |

Each save still passes through the backing engine's atomic batch and durability barrier. The initial load and publication cost memory and CPU. Select through DI per repository and measure with the intended data.

## Embedded use

Reference `src/InterfaceDB.Storage.Blocks/InterfaceDB.Storage.Blocks.csproj` in a private .NET 10 test application. Keep the existing contract, storage identity, serializer registration, runtime type allowlist, encryption provider and backing geometry. Choose **one** registration per database key. The examples assume an existing `IDbContractConfigDto<T>` called `config` and its supported policy.

```csharp
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Resident;
using InterfaceDB.Repositories;

var layout = new ResidentOptions
{
    MaximumResidentBytes = 64L * 1024 * 1024,
    MaximumTransactionsPerFlush = 16
};
services.AddResidentBlockRepository(config,
    options: new BlockStoreOptions { BlockSize = 16 * 1024 },
    resident: layout, storagePolicy: policy);
```

For an Orion repository with a 4 KiB threshold, select this registration on its own.

```csharp
services.AddResidentOrderedTreeRepository(config,
    options: new OrderedTreeStoreOptions { LeafBytes = 8192 },
    resident: layout with { PayloadPolicy = new InlinePayloads(4096) },
    storagePolicy: policy);
```

The layout and physical choice are independent. The threshold applies to the complete encoded value at the storage boundary, including any encryption overhead. An encoded length equal to the threshold stays inline. An omitted policy keeps everything. The comparison threshold is illustrative. A custom `IResidentPayloadPolicy` must be deterministic and thread-safe.

The same existing typed adapter owns keys, indexes, revision conflicts, relationships, detached reads, notifications and serialization. Its existing limits apply, including no automatic contract migrations, retained edit versions, persistent search catalog or index write-behind. The runtime fails registration for unsupported settings. Do not change a production policy to make it pass this experiment.

## Native TCP host

Pass the journal factory into the existing encoded store. Supply the usual registration, account provider, access policy, TLS, server search, limits and ownership lifecycle on the host. Keep this host and the embedded examples on separate stores. The client still uses its ordinary TCP repository.

```csharp
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Engine.Storage.Resident;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Repositories;

var factory = ResidentStorage.ForBlocks(new ResidentOptions
{
    PayloadPolicy = new InlinePayloads(512)
});
await using var store = await JournaledEncodedEnvelopeStore<ResidentRecord, long>
    .OpenAsync(factory.Journal, directory,
        new BlockStoreOptions { BlockSize = 16384, MaximumRecordBytes = 16 * 1024 * 1024 });
```

Use `ResidentStorage.ForOrderedTree(...).Journal` and matching `OrderedTreeStoreOptions` for Orion. Keep protocol and storage limits compatible with the maximum envelope and change journal. The storage layer retains opaque bytes. It never decodes an application object. A typed server query or a policy that already requires decoding still runs in its usual layer.

## Resource and consistency rules

- Open verifies the native store first. The exclusive owner obtains a stable key inventory. The inline path uses validated length metadata when available. Unknown sizes go through a bounded verified read. Size metadata alone cannot return data.
- A transaction prepares a structurally shared directory, commits the backing batch, pairs it with a physical snapshot, then publishes it before acknowledgement. A reader pins one version, including absences. The short publication lock never covers disk I/O. Verified change history consults the matching physical generation. Reads hand out independent buffers.
- `MaximumResidentBytes` defaults to 64 MiB per committed directory. Each key costs eight logical framing bytes plus its UTF-8 length, plus any retained payload. All metadata and feed entries count. The limit excludes CLR objects, page caches, backing indexes, read windows, temporary buffers, queued work and older pinned generations. It is **not** an RSS limit. A store that cannot fit refuses to open and releases its lease. A transaction that cannot fit is refused before any write.
- Explicit snapshots and scans must be disposed promptly. The default limit is 128 concurrent pins. A leaked view can retain an old directory and its physical locations. Exceeding the limit rejects the new view. Observe `IResidentStore.Statistics` for encoded bytes, referenced records, pins, waiting requests and publications.
- The bounded queue accepts up to 64 waiting requests and 64 MiB of staged logical bytes by default, excluding the active group. It never waits to fill a group. Disjoint queued atomic requests can share a publication up to the lower applicable limits. An overlapping request stops the group. A single caller's transaction is never split. Set `MaximumTransactionsPerFlush = 1` to disable combining. The backing batch limits and single-put grouping limit still apply.
- Cancellation before submission removes just that request. Once a durability operation is submitted, all participating callers must learn its outcome. Only a confirmed pre-write capacity refusal permits a new attempt with the original individual transactions. Unknown failures invalidate the session, including pinned readers. Reopen and inspect durable state before deciding whether to try again. A missing acknowledgement does not imply that nothing committed.
- Writers reaching the existing TCP history gate in separate calls may already be serialized. Overlapping history keys also prevent grouping. No throughput improvement for that path is assumed.
- To switch back, dispose all readers and close the session. Open the same directory with the ordinary provider, the original format settings and the same serializer and encryption configuration. Offline compaction delegates to that provider. Switching from Titan to Orion would still be a data migration.

## Verification

The source tests cover the two layouts, two backings, pinned views, capacity and cancellation, integrity, typed repository behavior, authenticated sessions and durability. The shared TCP comparison executable accepts `resident-titan`, `resident-titan-8k`, `resident-titan-16k`, `resident-orion` and the equivalent four `inline-` selections. The existing profiles remain unchanged. Without a size suffix the Titan runner profiles use 4 KiB blocks. The ordinary inline runner profiles retain values up to 512 bytes.

| Extra control | What it tests |
| --- | --- |
| `orion-cache-16m`, `titan-16k-cache-16m` | The existing provider with a 16 MiB backing cache |
| `resident-orion-nocache`, `resident-titan-16k-nocache` | A 16 MiB fully resident directory with the backing cache off |
| `inline-orion-4k` | Orion with a 4 KiB encoded cutoff, 16 MiB directory and default leaf cache |

Use `orion` and `titan-16k` as the unmodified controls. The memory limits apply to distinct data structures. Record process memory separately. If the record and history inventory exceeds the limit, keep that capacity rejection in the report and select suitable bounds for a new experiment. There is no silent fallback.

Use a new output path each time. The following is a functional run with no timed iterations.

```powershell
dotnet run -c Release --project experiments/BlockStorage.Batches -- --typed-tcp-comparison --auth=password --features=none --batch-profile=grouped --tcp-store=inline-orion-4k --verify-only --records=200 --output=C:/Temp/InterfaceDB-ResidentChecks/inline-orion-4k.json
```

Set the test process's TEMP, TMP and TMPDIR to an owned scratch directory under `C:\Temp` before running. Add `--protobuf` for Protocol Buffers. Do not rank the layouts from a verification-only run.
