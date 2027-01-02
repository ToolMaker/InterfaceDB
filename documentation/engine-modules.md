<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Core and storage modules

Applications still register a named repository and use `IRepository<TContract>`. The split gives implementers a place to work on indexing, revision rules, or physical storage without reimplementing the C# contract model.

For the current package imports and source projects, see the [namespace hierarchy and import guide](namespace-hierarchy.md).

Read [licensing and attribution](licensing.md) before deploying preview.25.
The two standalone abstraction packages remain MIT. The other runtime packages
use the source-available license with the exceptions in section 1A.

## Serializer split after preview.24

Preview.25 adds `InterfaceDB.Serialization.MessagePack` and optional `InterfaceDB.Analytics`.
The main package installs the MessagePack provider automatically. The optional Protobuf
provider and the MessagePack provider both depend on
`InterfaceDB.Core.Abstractions` and can be built independently. Neither provider
depends on a repository, storage engine or transport. Read the
[serializer guide](serializer-configuration.md#serializer-packages-in-the-next-build)
before rebuilding extensions.

## What to install

Use `1.0.0-preview.25` for every InterfaceDB package you reference. The [20 runtime packages](../Scripts/PackageProjects.json) target .NET 10. Follow the [upgrade steps](preview25-release-notes.md) for an existing application. The 18 published preview.24 packages retain their original [MIT licence](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/LICENSE). See the [previous verification report](preview24-validation.md#signed-archive-hashes).

Choose packages by what the application does. NuGet restores their dependencies automatically. Register each capability at the composition root. Adding a package alone leaves authentication, storage and index policies unchanged.

| Application need | Package | What it supplies |
| --- | --- | --- |
| [File](getting-started.md) or [Memory](memory-repository.md) | `InterfaceDB` | Typed repositories, contract attributes, built-in MessagePack, indexing and DI registrations. |
| [Local analytics](analytics.md) | `InterfaceDB.Analytics` | Optional reports and measured overlap estimates for the query planner. |
| [SegmentCore](segment-core-storage-provider.md) | `InterfaceDB.Storage.SegmentCore` | Append-only storage and the base package. |
| [Atlas](atlas-storage-provider.md) | `InterfaceDB.Storage.Atlas` | Storage partitioned by physical key prefix and the base package. Reference both log providers explicitly if you use both. |
| [Online TCP client or host](tcp-repository.md) | `InterfaceDB.Transport` | TLS transport and typed repositories. This also restores Authentication and SegmentCore. The client can run without a local database. |
| [Authentication services](jwt-authentication.md) | `InterfaceDB.Authentication` | JWT validation, token acquisition and the provider for [native database accounts](native-account-authentication.md). The transport package supplies the TCP integration. |
| [Local and remote repositories](local-remote-repositories.md), [peer replication](peer-replicated-repository.md) or [provider migration](storage-migration.md) | `InterfaceDB.Repositories` | Repository composition and migration. Add the storage providers your application uses. |
| [Server-managed setups](server-managed-setups.md) or peer relay over TCP | `InterfaceDB.Transport.Repositories` | Adapters that connect repository composition with the transport. Restores both packages. |
| Atlas for a managed setup | `InterfaceDB.Transport.Atlas` | Managed Atlas registration, including the Atlas provider and managed TCP adapters. |
| [Three-way merge](conflict-resolution.md) | `InterfaceDB.ConflictResolution` | An optional strategy for retained editing. |
| [Protobuf](protobuf-serialization.md) | `InterfaceDB.Serialization.Protobuf` | An alternative envelope serializer. Choose compatible serializers on both ends of an opaque TCP connection. |
| [Routing contracts and measurements](network-managers.md) | `InterfaceDB.Networking` | Shared network types, route measurements and handover support. |
| [Peer routing](network-managers.md#p2p-setup) | `InterfaceDB.Networking.P2P` | Routing with volunteer hubs and backup paths. Includes the networking dependency. |
| [Server routing](network-managers.md#dynamic-servers) | `InterfaceDB.Networking.DynamicServers` | Routing through server sessions with demand-based placement and handover. Includes the networking dependency. |

### Index and storage dependencies

The following six packages arrive with `InterfaceDB`. Application code can select [indexes by attribute](indexes.md#choose-modes-per-property) without referencing them individually. Authors of custom providers can depend on the relevant abstractions.

| Package | Responsibility |
| --- | --- |
| `InterfaceDB.Serialization.MessagePack` | Default IDB6 serializer and binary value codecs. |
| `InterfaceDB.Core.Abstractions` | Property index contracts, including `IPropertyIndexFactory`, optional `IIndexStatistics`, comparison operators and range bounds. |
| `InterfaceDB.Core` | Managed algorithms, including the RadixForge text indexes, read ordering and revision rules. |
| `InterfaceDB.Storage.Abstractions` | Provider contracts, including `IIndexRepositoryFactory` for resident rows. |
| `InterfaceDB.Storage.File` | Low-level file access, durable writes and publication. |
| `InterfaceDB.Storage.Memory` | Resident storage and capacity accounting. The default index repository uses these primitives. |

For example, an application that uses a File repository and wants fast suffix searches can install `InterfaceDB` and declare the [suffix mode](indexes.md#choose-modes-per-property). An application with two independent stores can [override lookup behavior for just one database](indexes.md#use-the-same-interface-in-two-databases). A TCP host can configure [server search](tcp-repository.md#server-side-search) and choose whether to save [encrypted restart checkpoints](local-search-indexes.md#tcp-host). The data policy continues to govern access in all remote cases.

File and Memory keep their typed registration methods in `Idb.Libraries.dll`. Restore, rebuild and publish the application with matching versions so the deployment includes all its dependencies. Some assembly names still contain `Commercial`. Use the new `InterfaceDB` namespaces and recompile consumers. Check [current format requirements](current-runtime.md) before reopening an existing store. Rebuild extensions using [record identity](envelope-revisions.md#using-the-read-only-identity) and upgrade typed TCP clients and hosts together.

## Source map

The right column suggests module paths for a future Rust implementation. Start at the same functional area in each language. For example, a developer looking for revision rules in `InterfaceDB.Engine.Revisions` would look under `core::revisions` in Rust. Each language keeps its own idioms for contracts and implementations. There is no native library, binary interface or cross-language file compatibility guarantee in this change.

| C# namespace | Responsibility | Corresponding module path |
| --- | --- | --- |
| `InterfaceDB.Engine.Indexes` | Index operations, explicit feature flags and range bounds | `core::abstractions::indexes` |
| `InterfaceDB.Engine.Indexes` | Scalar normalization and index implementations | `core::indexes` |
| `InterfaceDB.Engine.Reads` | Restore request order and limit physical read windows | `core::reads` |
| `InterfaceDB.Engine.Revisions` | Monotonic timestamps, committed revisions and write guards | `core::revisions` |
| `InterfaceDB.Engine.Storage.Records` | Key lookup, scans, owned writes, batches, journal and checkpoints | `storage::abstractions::records` |
| `InterfaceDB.Engine.Storage.Files.Contracts` | File handles, proposals, durability and read windows | `storage::abstractions::files` |
| `InterfaceDB.Engine.Storage.Memory` | Resident record metadata, atomic publication and index repository contracts | `storage::abstractions::memory` |
| `InterfaceDB.Engine.Storage.Files` | File I/O, publication, leases and durable clock files | `storage::files` |
| `InterfaceDB.Engine.Storage.Files.Segments` | Bounded reads and frame checksum routine shared by the two log stores | `storage::files::segments` |
| `InterfaceDB.Engine.Storage.Files.Transfers` | Platform-specific transfer operations | `storage::files::transfers` |
| `InterfaceDB.Engine.Storage.Memory` | Resident records, index rows, key groups and capacity accounting | `storage::memory` |
| `InterfaceDB.Engine.Storage.SegmentCore` | Store, transactions, maintenance and managed provider registration | `storage::segment_core` |
| `InterfaceDB.Engine.Storage.SegmentCore.ObjectLog` | Append, flush and journal record operations | `storage::segment_core::object_log` |
| `InterfaceDB.Engine.Storage.SegmentCore.Sessions` | SegmentCore session and factory | `storage::segment_core::sessions` |
| `InterfaceDB.Engine.Storage.Atlas` | Partitioned store, transactions, maintenance and managed provider registration | `storage::atlas_core` |
| `InterfaceDB.Engine.Storage.Atlas.Internal` | Partition layouts, group logs and checkpoint metadata | `storage::atlas_core::internal` |
| `InterfaceDB.Engine.Storage.Atlas.Sessions` | Atlas session and factory | `storage::atlas_core::sessions` |

The Rust paths are suggestions for future work. C# contracts and implementations can share a namespace across assemblies. Atlas keeps its `AtlasCore` assembly name and uses the `InterfaceDB.Engine.Storage.Atlas` namespace. A provider author can implement the record reader contract separately from the rest of the store.

### Dependency direction in the source build

```text
InterfaceDB.Core                 -> InterfaceDB.Core.Abstractions
InterfaceDB.Storage.File         -> InterfaceDB.Storage.Abstractions
InterfaceDB.Storage.Memory       -> InterfaceDB.Storage.Abstractions

InterfaceDB.Serialization.MessagePack -> InterfaceDB.Core.Abstractions + MessagePack
InterfaceDB.Serialization.Protobuf    -> InterfaceDB.Core.Abstractions + protobuf-net

InterfaceDB (Idb.Libraries)      -> five core/storage modules + Serialization.MessagePack
InterfaceDB.Analytics           -> InterfaceDB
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
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Files.Segments;
using InterfaceDB.Repositories;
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
using InterfaceDB.Engine.Storage.Records;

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
