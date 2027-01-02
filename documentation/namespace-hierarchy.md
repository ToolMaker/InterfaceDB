<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB interface and namespace layout

The current source uses one case-sensitive root, `InterfaceDB`. Application code works with typed objects in `Repositories`. Physical records and engine-owned transactions live in `Engine.Storage`. The same namespaces can span several assemblies.

This is a breaking source and binary change. The [preview.25 guide](getting-started.md) and downloadable examples use this layout. See the [upgrade checklist](preview25-release-notes.md) and rebuild the complete set of dependencies.

## Source hierarchy

Each line below represents a namespace. Names on the right are representative interfaces or responsibilities. Indentation shows ownership. See the separate inheritance diagram for base interfaces.

```text
InterfaceDB
├── Contracts                         IStoredContract<T>, IObjectEnvelope<T>
│   └── Migrations                    IMigration, IContractMigrationCodec
├── Repositories                      IRepository<T>, IRecordBatchReader<T>
│   ├── Envelopes                     IEnvelopeRepository<T>, IEnvelopeLifecycle<T>
│   ├── Adapters
│   │   ├── Embedded                  SegmentCore and Atlas adapters
│   │   ├── Files                     File envelope reader and writer
│   │   └── Memory                    IMemoryRepositoryControl<T>
│   ├── Relationships                 IRelationship<TSource, TTarget, TKey>
│   ├── Notifications                 IRepositoryNotifications<T>
│   ├── Reporting                     IReportSource<T>, IGroup
│   ├── Synchronization               IRepositoryChangeNotifications
│   ├── Resilient                     IResilientRepository<T>
│   ├── Peers                         IPeerConnection, IPeerJournal
│   └── Conflicts                     Conflict resolution
├── Engine
│   ├── Queries                       Query planning and predicate compilation
│   ├── Indexes                       IIndexManager<T>, IPropertyIndex
│   ├── Reads                         IReadExecutionPolicy
│   ├── Caching                       ICache<T>
│   ├── Revisions                     IWriteConflictStrategy<T>
│   ├── Maintenance                   ICompactionPolicy
│   ├── Diagnostics                   IDatabaseTelemetry
│   └── Storage
│       ├── Records                   IRecordReader, IRecordWriter, IRecordSession<TRecord>
│       ├── Transactions              IStorageTransaction, IAtomicRecordBatch
│       ├── Files                     Durable file operations and publication
│       ├── Memory                    IResidentStore<TRecord>, IIndexRepository<TRow>
│       ├── SegmentCore               ISegmentCoreTransaction
│       │   └── Sessions              ISegmentCoreSession
│       ├── Atlas                     IAtlasCoreTransaction
│       │   └── Sessions              IAtlasCoreSession
│       └── Migrations                IStorageMigration<T>
├── Serialization                     IObjectSerializer<T>, binary codecs, MessagePack, Protobuf
├── Security                          Authentication, authorization, encryption
├── Networking                        Routing, P2P, dynamic servers, TCP
├── Tools                             Designer, analyzers, migration CLI
└── Development                       Tests, samples, benchmarks, experiments
```

In Designer, open the checkout and choose **Architecture → Namespaces → InterfaceDB**. Open **Engine → Storage** to compare providers. Check **Transactions**, **SegmentCore** and **Atlas**, then turn on **Extends**. To see how objects reach the engines, also check **Repositories → Envelopes** and **Repositories → Adapters → Embedded** and enable **Implements**, **Uses** and **Calls**.

## How the interfaces fit together

| Boundary | What it owns | Where to look today |
| --- | --- | --- |
| Application API | `IRepository<T>` accepts typed objects and exposes queries. For the embedded providers, DI supplies `InterfaceRepositoryDb<T>`. | [Application repository](../Idb.Libraries/Abstraction/Services/Repository/IRepository.cs) |
| Envelopes | `IEnvelopeLifecycle<T>` wraps and unwraps objects. `IEnvelopeRepository<T>` reads, writes, retrieves and deletes their envelopes. | [Lifecycle](../Idb.Libraries/Abstraction/Services/IEnvelopeLifecycle.cs) and [persistence](../Idb.Libraries/Abstraction/Services/Serialization/IEnvelopeRepository.cs) |
| Typed adapters | `AtlasCoreEnvelopeRepository<T>` and `SegmentCoreEnvelopeRepository<T>` each implement `IEnvelopeRepository<T>`. Both use `EmbeddedRepository<T, TRecord>` for common work. | [Atlas adapter](../src/InterfaceDB.Storage.Atlas/InterfaceDbProvider/AtlasCoreEnvelopeRepository.cs) and [SegmentCore adapter](../InterfaceDB.Storage.SegmentCore/InterfaceDbProvider/SegmentCoreEnvelopeRepository.cs) |
| Storage session | `IEmbeddedStorageSession<TRecord>` extends `IRecordSession<TRecord>`. A single save hands a physical key and serialized bytes to `IRecordWriter.SaveOwnedAsync`. | [Embedded session](../Idb.Libraries/Abstraction/Services/Serialization/IEmbeddedStorageSession.cs), [record session](../src/InterfaceDB.Storage.Abstractions/Records/IRecordSession.cs) and [write path](../Idb.Libraries/Implementation/Repositories/Embedded/EmbeddedRepository.Writes.cs) |

### Where the engines differ

| | SegmentCore | Atlas |
| --- | --- | --- |
| Session | [ISegmentCoreSession](../InterfaceDB.Storage.SegmentCore/Sessions/SegmentCoreSession.cs) | [IAtlasCoreSession](../src/InterfaceDB.Storage.Atlas/Sessions/AtlasCoreSession.cs) |
| Record placement | [Hash the physical key to a configured stripe](../InterfaceDB.Storage.SegmentCore/SegmentCore/SegmentCoreHashRouting.cs) | [Route by physical key prefix](../src/InterfaceDB.Storage.Atlas/Internal/HybridPlacementDirectory.cs). Dynamic groups can split as they grow. |
| Commit and recovery | [SegmentCoreStore](../InterfaceDB.Storage.SegmentCore/SegmentCore/SegmentCoreStore.cs) tracks writes across stripes. | [AtlasCoreStore](../src/InterfaceDB.Storage.Atlas/AtlasCoreStore.cs) tracks writes across partition groups. |

Keep placement specific to each engine. Atlas exposes route generations and split operations internally. Hashing a key to a stripe needs a smaller set of operations. A common placement interface is an open question for a future consumer that needs both.

The [memory repository](memory-repository.md) can keep a full dataset in RAM and optionally deliver changes to a backing repository. `Engine.Storage.Memory` supplies the resident data structures, including ones used by indexes. The file and memory adapters have their own capabilities. Only the log-backed adapters require the embedded storage session.

## Transaction design

```text
IStorageTransaction : IAsyncDisposable
├── ISegmentCoreTransaction
└── IAtlasCoreTransaction
```

The [shared transaction contract](../src/InterfaceDB.Storage.Abstractions/Transactions/IStorageTransaction.cs) owns `Id`, `CommitAsync`, `RollbackAsync` and asynchronous disposal. [SegmentCore](../InterfaceDB.Storage.SegmentCore/SegmentCore/SegmentCoreTransactions.cs) and [Atlas](../src/InterfaceDB.Storage.Atlas/AtlasCoreTransactions.cs) add their own state, pending counts and record operations. The shared [contract tests](../tests/Shared/RecordSessionContract.cs) run through both stores and both commit protocols.

[Atomic batches](../src/InterfaceDB.Storage.Abstractions/Transactions/AtomicRecordBatch.cs) expose a smaller capability. A batch can stage mutations and commit within one store. Disposing an uncommitted batch discards staged work. [IRecordWriter and ICheckpointStore](../src/InterfaceDB.Storage.Abstractions/Records/IRecordWriter.cs) remain under `Records`.

A store creates and owns each transaction. Its format fixes the commit protocol. Reopening cannot switch protocols, and the control interface cannot commit across independent stores. A failed commit can leave the outcome unknown.

## An application author's view

Two imports cover the contract and repository in this example. Keep application-owned types in their existing namespaces.

```csharp
using System.Threading.Tasks;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;

namespace Orders.Sales;

[StorageScope(VersionTag = "1.0.0")]
public interface IOrder : IStoredContract<IOrder>
{
    string Number { get; set; }
}

public sealed class OrderLookup(IRepository<IOrder> orders)
{
    public ValueTask<IOrder?> FindAsync(string number) =>
        orders.QueryFirstAsync(order => order.Number == number);
}
```

Import `InterfaceDB.Engine.Storage` for a storage policy at the composition root. Register providers there and keep consumers dependent on the capabilities they use. The namespace change leaves DI registrations, lifetimes and provider selection intact.

### Where similar names diverge

- **Memory.** `Repositories.Adapters.Memory` exposes repository behavior. `Engine.Storage.Memory` owns resident rows and in-memory index storage. `Engine.Indexes` owns the reusable algorithms. `Engine.Caching` owns cached copies and invalidation.
- **Files.** `Repositories.Adapters.Files` reads and writes object envelopes. `Engine.Storage.Files` handles durable file operations. The shared `Engine.Storage.Files.Contracts.IDurableFileSystem` and `Engine.Storage.SegmentCore.ObjectLog.IDurableFileSystem` are different types with the same short name. Preserve both identities and use explicit aliases in files that need both.
- **Serialization.** `Repositories.Adapters.Files.FileObjectWriter<T>` owns file persistence, including its partial declaration in `FileRetainedEditing.cs`. `Security.Encryption.StorageEncryptionContext` owns encryption context. Codec APIs live in `Serialization`.
- **Tools.** `NamespaceTree` lives in `Tools.Designer.Architecture`. Source discovery and the C# scanner belong under `Tools.Designer.Analysis`. The root applies to the Designer implementation. Designer must still display the real namespaces declared by each project it scans.

## Updating imports

A former namespace can split across several features. Choose the import for the symbol you use.

| Symbol | Current namespace |
| --- | --- |
| `IStoredContract<T>`, `IObjectEnvelope<T>`, `IDbContractConfigDto<T>`, `StorageScope`, `SearchIndex`, `SearchIndexMode` | `InterfaceDB.Contracts` |
| `IMigration`, `IContractMigrationCodec` | `InterfaceDB.Contracts.Migrations` |
| `IRepository<T>`, `ContractRepositoryType`, built-in repository registration | `InterfaceDB.Repositories` |
| `QueryPageAsync`, `IPage<T>`, `IMultiIndexPage<T>`, `QueryOrder<T>`, `PageConsistency`, `SearchMarkers` | `InterfaceDB.Repositories` |
| `IQueryPlanner`, `IQueryPlanCache`, `IPageStrategy`, `IPaginationStrategyResolver`, `IQueryAccessScope`, `IPageWindowStore` | `InterfaceDB.Repositories` |
| `IEnvelopeLifecycle<T>`, `IEnvelopeRepository<T>` | `InterfaceDB.Repositories.Envelopes` |
| `IIndexManager<T>`, `IPropertyIndex`, `MultiIndexQuery<T>`, `ITextEmbeddingProvider`, `IMultiIndexRanker` | `InterfaceDB.Engine.Indexes` |
| `IVectorIndexFactory`, `IVectorIndex`, `IDirectVectorSelection`, `IOrderedPageIndexFactory`, `IOrderedPageIndex` | `InterfaceDB.Engine.Indexes` |
| `TrackedObjectAttribute`, `TrackedPropertyAttribute`, `IObjectChangeTrackerFactory<T>`, `IObjectChangeTracker<T>`, `PersistChangesResult<T>` and the object editing extensions | `InterfaceDB.Contracts` |
| `ChangeTrackingMode`, `AddObjectChangeTracking`, `IRepositoryWriteQueue<T>` | `InterfaceDB.Repositories` |
| `IStorageCompressor`, `IScalarEnvelopeWriterFactory<T>` | `InterfaceDB.Serialization` |
| Titan block and Orion ordered-tree implementations | `InterfaceDB.Engine.Storage.Titan` and `InterfaceDB.Engine.Storage.Orion` |
| `StoragePolicy`, `StorageDurabilityMode` | `InterfaceDB.Engine.Storage` |
| `IRecordSession<TRecord>`, `IRecordWriter`, `IEmbeddedStorageSession<TRecord>` | `InterfaceDB.Engine.Storage.Records` |
| `IStorageTransaction`, `IAtomicBatchSource<TBatch>`, `IAtomicRecordBatch`, `IOwnedRecordBatch` | `InterfaceDB.Engine.Storage.Transactions` |
| `IAtlasCoreTransaction`, `AtlasCoreStore` | `InterfaceDB.Engine.Storage.Atlas` |
| `ISegmentCoreTransaction`, `SegmentCoreStore` | `InterfaceDB.Engine.Storage.SegmentCore` |
| `IObjectSerializer<T>`, `StoredRuntimeTypeAllowlist<T>` | `InterfaceDB.Serialization` |
| `IEncryptor`, `StorageEncryptionContext` | `InterfaceDB.Security.Encryption` |
| `TcpStoreHost`, `TcpEncodedEnvelopeStore` | `InterfaceDB.Networking.Tcp` |

## Compatibility and contributions

- Keep project paths, package IDs, assembly names, registration lifetimes and provider selection stable. Update C# imports, qualified names, reflection strings and generated code together. The analyzers also recognize the previous contract and repository names.
- A namespace changes .NET type identity. Keep application contract namespaces and assembly names stable. Check persisted type identifiers, encryption context, dataset identifiers, access policies and migration checkpoints before upgrading. Use a tested migration if an identity must change. Never relax type allowlists to accept old names. The versioned Person samples and order examples now have explicit sample namespaces. Use fresh sample data for those demos.
- Give each project an appropriate `RootNamespace`. Keep the root free of declarations. Check linked files, partial types, Razor imports, XAML class names and explicit namespaced entry points. Preserve file-based directives and assembly attributes.
- Before release, verify the complete package set, independent consumers, recovery of existing databases, migration resume and mixed-version transport behavior. The checkout layout does not imply a package release.
