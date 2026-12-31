# Experimental Blocks and OrderedTree providers

The non-packable `InterfaceDB.Storage.Blocks` project contains two independently
selectable storage engines for development and measurement. Neither is qualified for
production. The [comparison report](../../documentation/ordered-tree-and-blocks.md)
contains the trade-offs, hardware, methodology, raw results and next steps.

| Choice | Physical organization | Main cost |
| --- | --- | --- |
| `Blocks` | Append groups of fixed-size pages. A resident dictionary maps each key to its committed bytes. | A small lone change still consumes at least one whole page. |
| `OrderedTree` | Append changed leaves and branches of a copy-on-write ordered tree. A resident directory routes keys to leaves by upper bound. | Random updates can rewrite many leaves. Read the [format notes](OrderedTree/README.md) before choosing it. |

Both keep envelope bytes opaque. They use the same typed repository adapter,
`EmbeddedRepository<T,TRecord>`, serializers, conflict handling, live indexes,
encryption hooks, reporting and disposable notifications. A read returns an
independent committed copy. A caller editing a cached object cannot change another
caller's results until a successful save.

The shared adapter declares detached read capability through `IRepositoryReadProfile`.
When an independent rollback witness is configured, a host must consult the repository
instead of serving a separate projection. An already verified strong-cache snapshot
is still usable under the [existing cache rules](../../documentation/security-maintenance.md).
Fresh storage reads and new writes must check the witness. Compaction preserves the
witnessed bytes and never creates a replacement witness.

## Registration

Both engines and both Blocks editions support the same optional
[private copies for repeated local reads](../../documentation/configuration.md#repeated-local-reads).
Choose `StorageObjectCacheMode.StrongObject` and a positive
`StoragePolicy.ScalarSnapshotBudgetBytes` on the local registration. The budget
defaults to zero and is separate from the storage engine's byte cache. This
keeps the edition limits, committed bytes and durability settings intact.
For clients updating several records over TCP, see the
[shared batch read option](../../documentation/tcp-repository.md#optional-keyed-read-and-batch-optimizations).

Reference `InterfaceDB.Storage.Blocks.csproj` from an experimental app targeting .NET 10.
Use the usual contract configuration and a separate data root for each independent
store. The configuration must specify `None` or the selected repository type.
Import `InterfaceDB.Repositories` for registration and edition selection. Use `InterfaceDB.Engine.Storage.Titan` for Blocks or `InterfaceDB.Engine.Storage.Orion` for OrderedTree. Both retain their existing C# type names, `IBlockStore` and `IOrderedTreeStore`. Each extends `InterfaceDB.Engine.Storage.Records.IRecordSession<TRecord>` and exposes atomic batches through `InterfaceDB.Engine.Storage.Transactions`. The shared resident layer is under `InterfaceDB.Engine.Storage.Resident`.

```csharp
var policy = StoragePolicy.Default with
{
    DurabilityMode = StorageDurabilityMode.Durable,
    UsePersistentSearchIndexCatalog = false,
    WatchStorageChanges = false
};

services.AddBlockRepository<IMyContract>(
    contractConfig,
    options: new BlockStoreOptions { BlockSize = 4 * 1024 },
    storagePolicy: policy,
    runtimeTypeAllowlist: new(typeof(MyContractImplementation)));

var repository = provider.GetRequiredKeyedService<IRepository<IMyContract>>(databaseKey);
await repository.InitializeAsync();
var committed = await repository.SaveAsync(new MyContractImplementation());
```

For the tree, use this registration with its own key and configuration.

```csharp
services.AddOrderedTreeRepository<IMyContract>(
    treeConfig,
    options: new OrderedTreeStoreOptions { LeafBytes = 8 * 1024 },
    storagePolicy: policy,
    runtimeTypeAllowlist: new(typeof(MyContractImplementation)));
```

The database key is the configuration's `EnvelopeDICacheKey` or its contract name.
Different keys can run together. Changing provider or version does **not** convert
existing data. Blocks stores `blocks/<version>/records.idbblocks`. OrderedTree stores
`ordered-tree/<version>/records.idbtree`. The encryption context identifiers are
`blocks-v1` and `ordered-tree-v1` respectively. An existing Blocks v1 file keeps its
original header, page size and encryption context.

Register a keyed `IObjectSerializer<T>` before the provider to supply a different
serializer. MessagePack is the default. Tests cover Protobuf and contextual encryption
with both serializers. When injecting a serializer, supply the encryption wrapper as
described in [serializer configuration](../../documentation/serializer-configuration.md).
The typed adapter resolves `IStorageSessionFactory<BlockStoreOptions, IBlockStore>`
or `IStorageSessionFactory<OrderedTreeStoreOptions, IOrderedTreeStore>` from DI.
A custom keyed factory takes precedence. The built-in factories accept
`IDurableFileSystem` and `ISegmentWindowReader` via the composition root.

## Titan Community

Titan is the user-facing name for the Blocks engine. The existing block registration,
`ContractRepositoryType.Blocks`, encryption context and directory layout stay in place.
Either edition reads the same data. Both are experimental and are excluded from NuGet.
Community is an opt-in throughput experiment per store. Both profiles are available
from this project. The edition flag does not enforce a license.

```csharp
services.AddTitanRepository<IMyContract>(
    contractConfig,
    edition: TitanEdition.Community,
    options: new BlockStoreOptions { BlockSize = 8 * 1024 },
    storagePolicy: policy,
    runtimeTypeAllowlist: new(typeof(MyContractImplementation)));
```

Use the durable policy shown above. Set the block size to match any existing file.
Omit the edition or use `TitanEdition.Full` for the original engine.
To switch, dispose the current provider and reopen the same store with the same keys,
serializer, version and physical options. Pass the original options to each registration.
The profile never changes stored records. For direct sessions use
`options.ForEdition(TitanEdition.Community)` when calling the factory.

Community intentionally pauses new work under sustained demand, even from one
busy caller. Each store has one asynchronous timer shared by its readers and writers.
A short burst after idle may see full speed. The aim is roughly half the sustained
throughput. Timer resolution, load, long operations and cache hits affect the ratio.
Some calls can wait tens of milliseconds longer.

Both profiles use the configured read limits, page cache, shared flushes and atomic
batch bounds. Successful writes still require the same durability barrier. Direct
store diagnostics expose cumulative pauses, deferred calls and elapsed pause time
in `IBlockStore.Statistics.Admission`. See the [measurement notes and TCP registration](../../documentation/titan-community.md)
before using the experiment.

### Direct TCP stores

Both Titan editions and Orion (OrderedTree) can supply a durable journal session
at the host composition root. Keep each alias in its own dedicated directory.
Keep the same provider, page settings and edition when reopening. Dispose the
host before its store. The two alternatives below use independent directories.

```csharp
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Repositories;

var blockOptions = new BlockStoreOptions().ForEdition(TitanEdition.Community);
await using var blocks = await JournaledEncodedEnvelopeStore<BlockRecord, long>
    .OpenAsync(new BlockStoreFactory().Journal, blocksPath, blockOptions, limits);
await using var tree = await JournaledEncodedEnvelopeStore<OrderedTreeRecord, long>
    .OpenAsync(new OrderedTreeStoreFactory().Journal, treePath, new OrderedTreeStoreOptions(), limits);
```

Supply the chosen `IEncodedEnvelopeStore` to the matching `TcpStoreRegistration`.
The typed [insert options](../../documentation/tcp-repository.md#optional-keyed-read-and-batch-optimizations)
are the same for all three. Each provider commits data and history atomically.
Unchanged history can reuse immutable bytes only after a checked, byte-for-byte
comparison. A mismatched candidate falls back to the current validated bytes.

Orion reads leaf metadata once at startup to build an in-memory table of live
key sizes. The table grows with the number of keys. Orion uses the ordinary
lease for reads. A checkpoint waits for earlier writes and reports the already
durable sequence. It does not rebuild the tree.

### Checking the shared batch workload

The non-packable [batch launcher](../../experiments/BlockStorage.Batches)
supplies the experimental store registrations to the
[typed comparison runner](../../StorageBenchmarks.Transactions/ProductionGate/SQL_COMPARISON.md#measuring-typed-batch-inserts).
Both executables use the same client, TLS login, six fields, result checks and
transport observations. Run from the repository root and choose a new output
file each time.

```powershell
$project = "experiments/BlockStorage.Batches"
dotnet run -c Release --project $project -- --typed-tcp-comparison --auth=password --records=401 --tcp-store=titan-community --batch-profile=grouped --verify-only --output=artifacts/community-check.json
```

Use `titan`, `titan-community` or `orion`. The two Titan configurations use
4 KiB blocks. Append `-8k` or `-16k` to either Titan name for the other block
sizes. The launcher also accepts `segmentcore`, `segmentcore-wal`, `atlas`
and `atlas-wal`. Pass `--protobuf` for the Protobuf mapping. The 401-row
check exercises two full groups followed by one row. Inspect
`InsertBatches.Calls` to confirm that the last row used an individual write.
Use `separate` for a control and `serializer-default` to test opt-out behavior.
The runner shares one process across host and client. Use it for diagnosis.
Keep physical deployment comparisons separate.

### Committed reads over TCP

Both Titan editions expose `IJournalSnapshotSource<BlockRecord>` to the
[transport journal](../../documentation/tcp-transport.md#committed-read-views).
Opening a view pins a committed sequence under the same short lock used by
local reads. Active readers at that sequence share a directory of replaced
locations. On publication, Titan retains the first old location for each key
that was visible in that view. Later inserts stay invisible, including reuse of
a deleted key. Unchanged keys continue to use the current directory.

The last reader releases the directory. Memory for previous locations grows
with the keys replaced across active generations. No record payload is copied
to open a view. File verification, admission limits, page caching, physical
read slots and the durable flush still apply. An uncertain store fault stops
existing views as well as new reads. This feature changes no file layout.

### Reading a batch through the TCP journal

Both editions can read a complete batch in request order. The TCP journal tries
this for a `GetMany` call or an enumeration page with at least 16 keys. Titan
checks the UTF-8 keys, encoded lengths and a conservative bound on page visits
before copying a payload. If the entire window fits, it captures immutable record
locations under the publication lock and releases that lock before page I/O.
A read lease pins the file. Every returned payload belongs to its caller, including
each occurrence of a repeated key. The storage layer never decodes a user object.

A miss, a tight byte budget, or too little page cache keeps the usual bounded
batch or individual read path. This includes stores with `CacheBytes = 0`.
Cancellation, corruption and storage errors propagate. They never trigger an
automatic retry. This requires no configuration, disk migration or wire upgrade.
Other journal implementations can opt in via `IOrderedJournalWindow<TRecord>`
without changing the standard physical-order `ReadManyAsync` contract.

## Controls and guarantees

| Setting | Default | Purpose |
| --- | ---: | --- |
| `BlockSize` | 16 KiB | Persisted Blocks page size, power of two from 4 to 64 KiB |
| `LeafBytes` | 8 KiB | Persisted tree leaf target, power of two from 1 to 64 KiB |
| `MaximumParallelReads` | 8 | Physical read windows per session, from 1 to 256. The typed storage policy may lower this value. |
| `CacheBytes` | 8 MiB | Encoded Blocks pages or estimated decoded tree leaf cost. Zero disables retention. |
| `MaximumPutsPerFlush` | 32 | Limit for already waiting, distinct single-key saves. One disables combining. |
| `IndexedReadKeys` | 2,048 | Maximum requested indexed window for small records. The shared decoder can reduce it. |
| `ScanBatchRecords` | 256 | Maximum rows in a scan window. The byte budget also applies. |
| `MaximumBatchBytes` | 32 MiB | Staged mutation budget. Does not truncate requested multi-read results. |
| `MaximumBatchRecords` | 4,096 | Maximum distinct staged mutations |
| `MaximumRecordBytes` | 4 MiB | Limit per stored envelope, also subject to the typed storage policy |
| `MaximumRecords` | 1,000,000 | Configured live key ceiling, not a tested scale claim |
| `MaximumKeyBytes` | 4 KiB | UTF-8 bytes per physical key |
| `MaximumCommitBytes` | 128 MiB | Tree-only limit including rewritten nodes and overflow objects |

The indexed read window expands only when the serializer and lifecycle support safe
parallel work. Its limit is at most 256 keys per worker, up to eight workers. The
low-memory profile, a record above 4 KiB, rotation-aware decoding or a single worker
keeps the window at 64 or below. This setting is independent of scan batching.

A single writer owns the append position. The first save can write immediately.
Only already waiting puts from different keys may share a durable group. Explicit
transactions and deletes retain separate commit boundaries. Admission is checked
before disk submission. If a combined group exceeds capacity, distinct requests
are considered individually in queue order. A cancellation before submission can
withdraw that caller. After submission the outcome is reported even if its token
was cancelled. A failed write or barrier faults the session and is never retried
automatically. Dispose and reopen to resolve the outcome before deciding what to do.

Readers can use the prior committed state during a flush. The writer publishes new
locations or the new tree root after the file barrier succeeds. Scans release locks
before calling user code. A protected scan always routes its windows through the
provided verifier. An ordinary raw scan retains its original immutable locations
or root, so edits during enumeration cannot replace its remaining results.

### Concurrency

A Blocks read takes the committed location for each requested key under a short
lock. An OrderedTree read takes a reference to the current immutable root. The
reader then verifies and copies bytes without holding the publication lock.
A replacement can be longer or shorter than the original. It appends new pages
without moving neighboring records. An old location remains readable for the
life of the open file. Offline compaction requires every session to close first.

Each experimental session limits simultaneous read windows to
`MaximumParallelReads`. Typed DI registration uses the smaller of this setting
and the normalized `StoragePolicy.MaxReadConcurrency`. Reducing it limits
concurrent working memory. It does not resize pages or change the format.
The [window reader contract](../InterfaceDB.Storage.Abstractions/Files/ISegmentWindowReader.cs)
requires thread safety even at a limit of one. A tree writer can still load a
leaf while preparing a change.

Shutdown stops admission and drains active read windows before closing the file.
A scan returns its read slot before yielding a batch or calling the verifier.
Separate repository calls can observe different commits. See the
[File comparison and concurrency tests](../../documentation/block-concurrency.md)
for the guarantees and their limits.

## Raw session and v1 block layout

```csharp
IStorageSessionFactory<BlockStoreOptions, IBlockStore> factory = new BlockStoreFactory();
await using var store = await factory.OpenAsync(directory, new());
await using var batch = await store.BeginBatchAsync();
await batch.SaveAsync("one", encodedEnvelope);
await batch.CommitAsync();
var ownedBytes = await store.GetAsync("one");
```

A batch copies buffers provided to `SaveAsync`. `SaveOwnedAsync` transfers ownership.
The caller must never mutate that buffer afterwards. Returned payloads are caller-owned.
Multi-reads return distinct hits and omit missing keys. Callers should bound their
input lists. Streaming provides bounded result windows.

Blocks v1 uses a 64-byte checksummed file header with a store ID and block size. A
group contains a mutation count and the key and value lengths, UTF-8 key and opaque
value for each mutation. A length of -1 denotes deletion. Pages carry a sequence,
ordinal, page count, group length, used length and CRC32. The encoder writes directly
into the final pages. An ordered read window can reuse a page even with zero cache.
Reopen validates complete groups and reconstructs the primary dictionary. Recovery
can discard a structurally incomplete tail. A complete, damaged group fails closed.
CRC32 detects accidental corruption. Encryption and optional record protection have
separate responsibilities.

## Explicit offline compaction

Close all sessions for the target physical store first. Pass the exact version
directory and the same physical options used to open it. This is a local maintenance
API. No startup job, timed cleanup or automatic conversion runs.

```csharp
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Repositories;

var maintenance = provider.GetRequiredKeyedService<IOfflineCompactor<BlockStoreOptions>>(databaseKey);
var options = provider.GetRequiredKeyedService<BlockStoreOptions>(databaseKey);
var directory = Path.Combine(dataRoot, "blocks", activeVersion);
var result = await maintenance.CompactAsync(directory, options, cancellationToken);
```

For OrderedTree use `IOfflineCompactor<OrderedTreeStoreOptions>` and
`Path.Combine(dataRoot, "ordered-tree", activeVersion)`. A custom session factory
must supply the compaction capability or a separately registered keyed implementation.

Compaction requires an existing file and the same exclusive lease as an open session.
It copies the exact header and live encoded values into sorted, bounded batches in
a temporary sibling file, closes and reopens that file, checks the count and compares
every key and value against the source. It replaces the original only if the candidate
is smaller. Revisions, encryption contexts and metadata remain unchanged. This operation
rewrites physical commit sequences. The counters describe the current file and are
unsuitable as application change cursors.

Allow disk space for both files and memory for the sorted key inventory and copy
windows. Cancellation ends at publication. A publication error can leave either
verified image at the original location. Reopen and verify before further maintenance.
A crash may leave a uniquely named `.pack-*` file. Opening a store ignores it. The
operation cleans up only its own candidate during normal execution. Truncated tails
require normal recovery before compaction. Keep an independent backup.

## Limits

This experiment does not provide online compaction, backup/restore APIs, historical
edit leases, persistent secondary-index catalogs, automatic version/provider upgrades,
or generic TCP-host registration. Both providers still read their files during recovery.
Existing repository defaults remain unchanged. Test on the target filesystem and
hardware before relying on durability. Process termination cannot establish power-loss
safety. See the [test and measurement instructions](../../experiments/BlockStorage/README.md).
