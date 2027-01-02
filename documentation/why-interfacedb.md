<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Why InterfaceDB

**[Getting started](guide/getting-started.md)** · [Compare features](../README.md#compare-features) · [Choose a task](guide/topics.md)

InterfaceDB is a source-available interface database for .NET. Your application depends on a versioned C# interface. You choose a provider through dependency injection.

## The Architectural Problem

Application cores often begin with clean domain interfaces and gradually acquire persistence concerns: database IDs, ORM annotations, table mappings, connection strings, serialization calls, paths, and provider-specific query APIs. Once those details enter application services, replacing or testing the storage layer becomes expensive.

A local application can keep storage decisions at the edge of the system.

```text
application service
    -> IRepository<TContract>
        -> IIndexManager<TContract>
            -> IEnvelopeRepository<TContract>
                -> configured storage provider
```

The core works with a contract interface and a repository abstraction. The composition root chooses storage, caching, durability, migration, and encryption behavior.

## One contract, multiple implementations

An ORM begins with a relational store and maps rows to objects. InterfaceDB begins with a versioned C# interface and stores whichever concrete implementation fulfilled that contract. The envelope records the implementation type, version, logical and physical identity, lifecycle state, cache preference, and encrypted-field metadata needed to reconstruct the object.

This design fits applications with these requirements.

- several implementations belong in one repository;
- domain code should not know file paths or relational schemas;
- stored object versions must remain explicit;
- local data should work without a server;
- storage behavior should be replaceable below one repository contract.

For example, a delivery and a collection can share one `IOrder` repository. A [subscriber](guide/events.md) can watch that order while another screen follows orders across both implementations.

## What The Abstraction Buys You

The enrollment service below only needs the repository contract.

```csharp
public sealed class EnrollmentService(IRepository<IPerson> people)
{
    public ValueTask<IPerson> EnrollAsync(IPerson person, CancellationToken cancellationToken)
        => people.SaveAsync(person, cancellationToken);
}
```

The service does not open files, serialize MessagePack, select a concrete student type during reload, maintain radix/range indexes, coordinate another process, or decrypt storage. Those responsibilities remain below the repository boundary.

This does not make storage behavior disappear. It makes the behavior explicit at the composition root, where infrastructure decisions belong.

## Moving a search closer to the records

A service can call `SearchManyAsync` with an expression on its contract. The application can [declare index modes](indexes.md) per property. With [server search](tcp-repository.md#server-side-search), a trusted host can evaluate eligible indexed conditions inside the authorized partition. The caller receives permitted objects and applies the full expression. An unindexed condition used alone can still require a complete authorized scan.

## Why Files?

Choose the File provider when individual files fit the application. Other [storage providers](guide/storage.md) use different layouts.

- objects can be inspected, copied, synchronized, or managed independently;
- a damaged object does not automatically make every object inaccessible;
- external file changes can be observed and reconciled;
- storage remains application-owned and serverless;
- simple backup tools can operate on the data directory.

Managing each file adds work for the filesystem. SegmentCore appends to logs, Atlas partitions writes across groups, and Memory keeps its records in process. The [performance archive](performance-archive.md) separates local measurements from network and cache results.

## When To Choose InterfaceDB

Choose it when you need several implementations behind a contract, explicit version upgrades, configurable indexes or notifications. [Link two repositories](guide/links.md) for a matching record, [connect to a host](guide/connect.md) for authorized remote access or [synchronize local and remote data](local-remote-repositories.md) for offline work.

Consider a relational system when you need general SQL, database-enforced foreign keys or transactions spanning independent stores. Both can coexist. InterfaceDB can own local application state while a relational system handles shared transactions.
