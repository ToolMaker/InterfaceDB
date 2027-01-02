<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Product Positioning

InterfaceDB is a source-available interface database built on SOLID principles. It gives .NET applications one repository API for versioned interface contracts. File, SegmentCore, Atlas and Memory can store different implementations of the same contract. A TCP host can apply access policies and run eligible indexed searches near the data.

## What It Is

InterfaceDB provides:

- `IRepository<TContract>` as the application-facing persistence boundary;
- versioned interface contracts;
- polymorphic concrete implementations;
- storage envelopes and identities;
- file persistence, serialization, caching, and change reconciliation;
- [record and repository subscriptions](guide/events.md)
- [configurable secondary indexes](indexes.md) and expression planning
- [typed TCP search](tcp-repository.md#server-side-search) and [account or membership isolation](repository-access.md)
- migrations and contract-baseline analysis;
- optional encryption and key rotation.

The intended dependency direction is from application services to contracts and repository abstractions. Infrastructure selects and configures the concrete provider at the composition root.

## What It Is Not

InterfaceDB is not:

- a relational ORM;
- a SQL query provider;
- a distributed database;
- a document collaboration engine;
- a persistent full-text or vector search engine;
- a distributed transaction coordinator.

InterfaceDB records the concrete implementation that fulfills each versioned interface. File stores one envelope per canonical file. SegmentCore and Atlas use append-only storage. Memory keeps a resident copy and can forward saves to backing repositories.

The optional basic TCP connector hosts one database and exposes the repository API with
disposable change hints. Separate packages add [local/remote composition](local-remote-repositories.md),
offline replay, [peer replication](peer-replicated-repository.md), storage migration and
conflict resolution. Basic TCP alone creates no persistent client database. See the
[package map](engine-modules.md#what-to-install).

## Comparison

| Concern | InterfaceDB | Serializer + files | SQLite/embedded SQL | ORM |
|---|---|---|---|---|
| Application API | Interface repository | Custom file calls | SQL/provider API | Object context/repository |
| Polymorphism behind one contract | Built in | Application-owned | Discriminator/mapping design | Mapping-dependent |
| Storage version/migration chain | Built in | Application-owned | Schema migration | Framework/tooling |
| Exact/range/prefix/suffix/contains indexes | In-memory with optional restart copies | Application-owned | Persistent B-tree/SQL indexes; text extensions vary | Database-backed |
| Per-object inspectable files | Yes | Usually | No | No |
| External file change reconciliation | Yes | Application-owned | Not object-file based | No |
| Multi-record transactions | SegmentCore/Atlas atomic batches | Usually no | Yes | Yes |
| Joins/aggregation | [Named two-store inner joins and existence filters](relationships.md) since preview.19. The [Studio source preview](cache-and-groups.md) supports grouped reports. | No | Yes | Yes |
| Encryption | Optional envelope/field AES-GCM | Application-owned | Provider/platform-dependent | Database/provider-dependent |
| Server/connection string required | No | No | No for embedded SQLite | Depends on provider |

## Strongest Use Cases

- desktop and local-first applications;
- embedded application-owned state;
- offline tools;
- plugin/configuration/catalog data with several concrete types;
- projects enforcing dependency inversion around persistence;
- object stores that benefit from independent files and external file awareness;
- domains that need explicit contract baselines and runtime object migration.

## Choose Another Store When

- records across independent contract stores must commit as one distributed transaction;
- arbitrary multi-way joins, general SQL aggregation or enforced relational constraints drive the workload;
- many remote users write concurrently;
- server clustering, automatic server failover or durable replicated consensus is required;
- persistent full-text, geospatial, fuzzy, or vector search is central;
- startup must reopen millions of indexed records immediately;
- maximum independently durable write throughput matters more than per-object files.

## Performance Position

The file provider has two profiles:

- `Performance` writes canonical object files directly for low local latency.
- `Durable` uses proposal publication, cross-process locks, and restart recovery.

Choose a comparison that matches the deployment. The [network results](tcp-comparison-20261224.md) measure full objects across TCP or HTTPS. Native SegmentCore handled some text lookups and batches faster than SQL Server in that run. Dapper returned broader result sets faster. A saved index can reduce work after a restart while adding shutdown work.

For an embedded comparison, distinguish hot object-cache reads from fresh materialization. Use `MetadataOnly` for the latter. A cold-media claim also needs a controlled filesystem cache. Earlier local measurements retain their original assumptions.

See the [performance archive](performance-archive.md) for database and cache comparisons and [Production Benchmark And Stress Gate](production-benchmark-gate.md) for the contract.

## Product Message

The strongest concise description is:

> InterfaceDB is a source-available interface database for .NET, built on SOLID principles. Define one C# interface, save and search across its implementations, and subscribe to changes. Dependency injection lets each repository choose its storage provider.

Avoid unsupported superlatives such as “the first” or “the fastest.” The public value proposition is specific, testable, and useful without them.
