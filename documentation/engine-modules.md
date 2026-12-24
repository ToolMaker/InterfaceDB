# Core and storage modules

Applications still register a named repository and use `IRepository<TContract>`. The split gives implementers a place to work on indexing, revision rules, or physical storage without reimplementing the C# contract model.

## What to install

| Application | Direct package reference |
| --- | --- |
| File or Memory | `InterfaceDB` |
| SegmentCore | `InterfaceDB.Storage.SegmentCore` |
| Atlas | `InterfaceDB.Storage.Atlas` |
| Both log stores | Reference both storage packages explicitly. |

All target .NET 10. Each log provider brings in `InterfaceDB`. The five modules below arrive as dependencies of `InterfaceDB`. File and Memory keep their typed registration methods in `Idb.Libraries.dll`. The two lower-level packages by themselves do not register repositories.

**Upgrading an application.** Restore and publish the whole application with matching package versions so its dependency manifest and deployment include the new DLLs. If your code used SegmentCore through Atlas's former transitive reference, add `InterfaceDB.Storage.SegmentCore` explicitly. The existing contract namespaces, provider assembly names, record formats and revision rules stay in place. This change requires no data migration, TCP connection or native runtime.

For [index configuration](indexes.md), contract discovery stays with the .NET repository. A scalar lookup provider and a private resident row repository supply the live data structures. A TCP host owns its own search registration and can attach [restart persistence](local-search-indexes.md) independently.

## Source map

The right column suggests module paths for a future Rust implementation. Start at the same functional area in each language. For example, a developer looking for revision rules in `Idb.Core.Revisions` would look under `core::revisions` in Rust. Each language keeps its own idioms for contracts and implementations. There is no native library, binary interface or cross-language file compatibility guarantee in this change.

| C# namespace | Responsibility | Corresponding module path |
| --- | --- | --- |
| `Idb.Core.Abstractions.Indexes` | Index operations, explicit feature flags and range bounds | `core::abstractions::indexes` |
| `Idb.Core.Indexes` | Scalar normalization and index implementations | `core::indexes` |
| `Idb.Core.Reads` | Restore request order and limit physical read windows | `core::reads` |
| `Idb.Core.Revisions` | Monotonic timestamps, committed revisions and write guards | `core::revisions` |
| `Idb.Storage.Abstractions.Records` | Key lookup, scans, owned writes, batches, journal and checkpoints | `storage::abstractions::records` |
| `Idb.Storage.Abstractions.Files` | File handles, proposals, durability and read windows | `storage::abstractions::files` |
| `Idb.Storage.Abstractions.Memory` | Resident record metadata, atomic publication and index repository contracts | `storage::abstractions::memory` |
| `Idb.Storage.Files` | File I/O, publication, leases and durable clock files | `storage::files` |
| `Idb.Storage.Files.Segments` | Bounded reads and frame checksum routine shared by the two log stores | `storage::files::segments` |
| `Idb.Storage.Files.Transfers` | Platform-specific transfer operations | `storage::files::transfers` |
| `Idb.Storage.Memory` | Resident records, index rows, key groups and capacity accounting | `storage::memory` |
| `Idb.Storage.SegmentCore` | Store, transactions, maintenance and managed provider registration | `storage::segment_core` |
| `Idb.Storage.SegmentCore.ObjectLog` | Append, flush and journal record operations | `storage::segment_core::object_log` |
| `Idb.Storage.SegmentCore.Sessions` | SegmentCore session and factory | `storage::segment_core::sessions` |
| `Idb.Storage.AtlasCore` | Partitioned store, transactions, maintenance and managed provider registration | `storage::atlas_core` |
| `Idb.Storage.AtlasCore.Internal` | Partition layouts, group logs and checkpoint metadata | `storage::atlas_core::internal` |
| `Idb.Storage.AtlasCore.Sessions` | Atlas session and factory | `storage::atlas_core::sessions` |

The paths follow the C# namespace below `Idb`, with Rust-style module casing. The package called `InterfaceDB.Storage.File` uses `Files` for its namespace to avoid collisions with `System.IO.File`. The Atlas package retains the existing `AtlasCore` assembly and namespace. In a future Rust implementation, `IRecordReader` would correspond to a `RecordReader` trait in `storage::abstractions::records`. A caller that reads keys would depend on that trait alone. The table describes which code to look for when switching languages. It does not require matching CLR types, attributes or byte layouts.

### Dependency direction

```text
InterfaceDB.Core                 -> InterfaceDB.Core.Abstractions
InterfaceDB.Storage.File         -> InterfaceDB.Storage.Abstractions
InterfaceDB.Storage.Memory       -> InterfaceDB.Storage.Abstractions

InterfaceDB (Idb.Libraries)      -> all five modules above
InterfaceDB.Storage.SegmentCore  -> InterfaceDB + Core + Storage.Abstractions + Storage.File
InterfaceDB.Storage.Atlas        -> InterfaceDB + Core + Storage.Abstractions + Storage.File
```

The arrows show direct InterfaceDB package references. The two abstraction packages have no InterfaceDB dependencies. Neither log provider references its sibling. Each still ships its typed adapter and engine together and uses managed services such as maintenance and retention. TCP has its own dependencies, including SegmentCore for its journal-backed store. An embedded application can use any of the four local providers without installing TCP.

## Where a request goes

1. The managed application defines the interface and its attributes. The existing repository, configuration and security layers interpret the contract, the selected store and any access scope. C# type discovery, LINQ expressions, migrations, encryption context and serialization stay on that side. The existing `StorageScope.FileNameFactory` and `HashIgnore` declarations retain their managed identities. This split does not introduce new runtime behavior for either attribute. Configure custom physical identity through the existing identity factory registration.
2. Core operates on values, keys, revisions and ordered requests. It has no knowledge of which user is signed in or which storage provider supplied a record.
3. The File adapter controls staging and publication. The Memory adapter applies policy and capacity checks before publishing a set of resident changes. The [shared embedded repository](../Idb.Libraries/Implementation/Repositories/Embedded) handles the typed read and write flow for SegmentCore and Atlas. Each provider opens its own session, controls its journal and performs its own validation and recovery.
4. On a log-store save, the coordinator checks revisions under the write guards and submits the encoded changes. It waits for the commit and any required protection update before publishing the saved state. It releases the writer guards before invoking user callbacks. An uncommitted batch is discarded on disposal. An uncertain commit requires reconciliation. Never assume it is safe to repeat that write.
5. On a read, the managed adapter verifies protected records, decodes the envelope and returns a detached value where the repository promises a copy. A batch can read distinct physical keys out of order. The managed read path restores the caller's order. The TCP layer keeps transport metadata, authorization and the wire protocol separate from raw record access.

### Windows File publication

Windows can refuse to replace a file while another handle is reading it, even with delete sharing. After a refused write-through replacement, the built-in reader waits asynchronously for that path. Other files remain readable. The publisher retries the same staged rename up to seven times, requesting 63 ms of sleep in total. Actual elapsed time depends on scheduling. The effective filesystem permissions, the sidecar lock and the requested durability still apply.

A persistent denial is an I/O error. The code never deletes the old value to force a replacement or reruns the repository operation, callbacks or revision assignment. The wait only coordinates readers using this process's built-in file service. An external program or a custom file provider can still hold the destination open. Create-only publication fails on a collision without a retry.

## Replacing one capability

Choose a service at application startup. Use the same database key as the contract configuration (`EnvelopeDICacheKey`). The built-in registrations work without additional configuration. Initialize a repository before the first query, including queries against a File store.

| Capability | What a replacement owns |
| --- | --- |
| `IPropertyIndexFactory` | A fresh index per indexed property. An unsupported operation must let the caller fall back to another plan. |
| `IIndexRepositoryFactory` | A fresh, empty [in-memory repository](../src/InterfaceDB.Storage.Abstractions/Memory/IIndexRepository.cs) of normalized rows for each owner. Physical keys use ordinal equality. |
| `IResidentStoreFactory` | A fresh resident store for each open. Concurrent readers must see a coherent batch. |
| `IFileRecordReader` and `IFileProposalWriter` | Opening a replaceable snapshot with `OpenReadAsync` and writing new staging files. The adapter retains publication and recovery. |
| `ISegmentWindowReader` | Filling a bounded buffer from an already-open segment handle. The provider plans and checks the read. |

The Memory provider uses the [same physical-key table](../src/InterfaceDB.Storage.Memory/MemoryIndexRepository.cs) for records and index rows. The index manager coordinates updates to those rows and the per-property lookup structures under one lock. It never serializes index rows through a nested application repository. This avoids recursive indexing and duplicate notifications.

Register an `IIndexRepositoryFactory` globally or by database key. A keyed registration takes precedence. A stateless factory can be shared, but each call must create an independent repository. The owner disposes it. For server searches the host can set `TcpSearchOptions.IndexRepositoryFactory` per store. Retention and eviction follow the existing authorized partition limits. The [local index settings](local-search-indexes.md) control when eligible embedded providers write their catalogs. TCP hosts can inject a separate `ITcpSearchIndexStore` to checkpoint the approved search values in the background. The host validates the scope and change cursor before reuse.

An index can return a null estimate if it cannot evaluate a comparison. It can also return null from `Search` or `SearchRange` after estimating. The planner then drops the candidate restriction and the repository evaluates the predicate against the available records. Return an empty set only for a supported search with no matches. The separate `BorrowExact` method supplies all matches under the caller's read lock when exact indexing is enabled. A null borrowed set means no matches.

For example, a host can select the built-in reader explicitly for just one repository. Replace `SegmentWindowReader.Instance` with a trusted implementation to try a different read strategy. Here `configuration` is the application's existing SegmentCore `IDbContractConfigDto<TContract>`.

```csharp
using Idb.Storage.Abstractions.Files;
using Idb.Storage.Files.Segments;
using Idb.Storage.SegmentCore;
using Microsoft.Extensions.DependencyInjection;

services.AddKeyedSingleton<ISegmentWindowReader>(
    configuration.EnvelopeDICacheKey, SegmentWindowReader.Instance);
services.AddSegmentCoreRepository(configuration);
```

The default session factory prefers a keyed reader, then a global service, then the built-in reader. This point covers coalesced reads in the typed log repositories, including hydration. Single-key I/O, maintenance, recovery, writes and the TCP journal retain their own paths. The engine rejects short reads and checks frames before deserialization. Reader implementations must be thread-safe, honor cancellation and complete all I/O before returning. They may neither retain nor close the borrowed handle or buffer. Only install trusted in-process implementations.

`IStorageSessionFactory<TOptions,TSession>` defines ownership of opening and disposing a store. Internal provider sessions add maintenance and admission capabilities to `IRecordSession<TRecord>`. TCP uses the smaller `IJournalSession<TCheckpoint>` contract. Normal transaction callers can reuse the input after `SaveAsync` returns. Only the internal owning path transfers freshly serialized buffers through `SaveOwnedAsync`. Implementing a window reader does not grant an application a writable replacement engine.

For a second language, carry over the module responsibilities, ownership rules and conformance tests. Define language-specific types for interfaces, callbacks, object values, async work and OS handles. A cross-language adapter would need its own explicit data layout and lifetime checks.

### A read-only storage component

For a component that reads an existing snapshot, reference only `InterfaceDB.Storage.Abstractions`. A caller that needs key lookup can accept `IRecordReader` directly. The example takes its own copy of each input and returns new bytes to each caller. It has no dependency on repository registration, a writer, or a particular storage engine.

```csharp
using Idb.Storage.Abstractions.Records;

public sealed class SnapshotReader : IRecordReader
{
    private readonly Dictionary<string, byte[]> _records;

    public SnapshotReader(IEnumerable<KeyValuePair<string, byte[]>> records)
        => _records = records.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);

    public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_records.TryGetValue(key, out var bytes) ? bytes.ToArray() : null);
    }

    public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_records.ContainsKey(key));
    }
}
```

This example serves trusted code that already has the snapshot. Raw records carry no authorization decision. Keep application data access behind the existing typed repository and its access policies. A writable provider also needs its own transaction, ownership, recovery and maintenance support.

## Following the same operation across implementations

Start at the language-specific repository and follow the capabilities it uses. For a request for keys `[B, missing, A, B]`, an engine may read `A` and `B` once each, in physical order. The typed repository returns `[B, A, B]`. The missing key never shifts the second copy of `B` into the wrong slot. Storage owns the bytes until it returns the records. The repository owns resolution, verification and materialization.

| Rule to preserve | C# reference |
| --- | --- |
| Planning can discard an unavailable index and still evaluate the original filter | [Query planning](../Idb.Libraries/Implementation/Indexes/SearchQueryPlanning.cs) |
| Restore duplicates and request order after reading distinct keys | [Ordered reads](../src/InterfaceDB.Core/Reads/OrderedReadBatch.cs) |
| Keep coalesced reads within the configured gap and byte limits | [Window planning](../src/InterfaceDB.Core/Reads/BulkReadWindow.cs) and [reader contract](../src/InterfaceDB.Storage.Abstractions/Files/ISegmentWindowReader.cs) |
| Keep application objects outside the physical record store | [Record reads](../src/InterfaceDB.Storage.Abstractions/Records/IRecordReader.cs) and [managed batch reader](../Idb.Libraries/Implementation/Serialization/EnvelopeBatchReader.cs) |
| Publish a complete batch, distinguish borrowed and transferred buffers, preserve ambiguous outcomes | [Atomic writes](../src/InterfaceDB.Storage.Abstractions/Records/IRecordWriter.cs) and [managed commits](../Idb.Libraries/Implementation/Repositories/Embedded/EmbeddedRepository.Writes.cs) |
| Release the store lease when the session is disposed | [Opening a session](../src/InterfaceDB.Storage.Abstractions/Records/IStorageSessionFactory.cs), [SegmentCore](../InterfaceDB.Storage.SegmentCore/Sessions/SegmentCoreSession.cs) and [Atlas](../src/InterfaceDB.Storage.Atlas/Sessions/AtlasCoreSession.cs) |

## How to verify the split

- [Module and keyed-registration tests](../InterfaceDb.Tests/MemoryRepositoryTests.EngineModules.cs) check references, independent stores and read limits.
- [Shared record-session tests](../tests/Shared/RecordSessionContract.cs) run from both the [SegmentCore](../InterfaceDB.Storage.SegmentCore.Tests/StorageSessionTests.cs) and [Atlas](../tests/InterfaceDB.Storage.Atlas.Tests/StorageSessionTests.cs) suites.
- [Package checks](../Scripts/Test-PublicPackageBoundary.ps1) inspect dependencies in each packed manifest. The [consumer test](../Scripts/Test-PackageConsumer.ps1) restores local packages into a clean cache.
- [Validation and measurements](engine-modules-validation.md) describe the managed baseline, test scope and limitations.
