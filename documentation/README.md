<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB documentation

**[Preview.25](preview25-release-notes.md)** · [NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.25) · [Verification](preview25-validation.md) · [First order](guide/getting-started.md) · [API guide](current-source.md) · [Choose a task](guide/topics.md) · [Reference by topic](#reference-by-topic) · [InterfaceDB](../README.md)

> **Upgrading from preview.24?** Review the [new terms and compatibility changes](preview25-release-notes.md), rebuild all dependent projects and test a backup before switching.

## Choose your starting point

| You have | Start here | What you will do |
| --- | --- | --- |
| A source checkout | [Product catalogue](guide/source-catalogue.md) · [Current API and upgrade checklist](current-source.md) | Track an edit, search words and vectors, and page through a grouped result |
| The preview.25 packages | [First order](guide/getting-started.md) · [Existing project](getting-started.md) | Save an order to disk and read it back on a second run |
| An existing store | [Deployment checks](current-runtime.md) · [Migrations](guide/migrate.md) | Verify the format and plan a recoverable upgrade |
| A performance question | [Time and space complexity](performance-profiling.md#time-and-space-complexity) · [Results by workload](performance-results.md) · [Telemetry](telemetry.md) | Separate earlier test results from the costs in your application |

## What would you like to do next?

- **[Edit a saved order](guide/orders.md)** — Follow a revision or add a second implementation.
- **[Update a screen automatically](guide/events.md)** — Watch a single record or listen to the whole repository.
- **[Search and link repositories](guide/search.md)** — Index an order number or [select orders by a customer’s current region](guide/links.md).
- **[Choose a storage provider](guide/storage.md)** — Compare File, SegmentCore, Atlas and Memory.
- **[Connect a second device](guide/connect.md)** — Use an online connection or keep a local copy.
- **[Protect data](guide/security.md)** — Choose sign-in, which records each user can access and how to protect stored data.
- **[Migrate existing data](guide/migrate.md)** — Change a contract, storage provider, serializer or key.
- **[See and measure the database](guide/tools.md)** — Open Interface DB Designer, build a report or inspect performance.

## Saving and indexing in preview.25

- [Choose a search operation](current-source.md#choose-a-search) explains the difference between whole values, individual words, substrings and vector proximity.
- [Search and group matches](storage-text-search.md) covers full text, vector models, eligibility, rankers, result filters and local dictionary conversion.
- [Understand self-healing indexes](indexes.md#what-happens-to-a-stale-match) explains automatic repair, policy registration and when to validate a store.
- [Build a local analytics report](analytics.md) for recurring totals or a one-time question. See [how counts, zero and null differ](cache-and-groups.md#when-a-value-is-missing).
- [Page a query](query-pages.md) covers Next, Previous, direct jumps and when to restart a search.
- [Choose a pagination strategy](pagination-strategies.md) sets per-index rules and the engine's final page policy. [Measured costs](pagination-measurements.md) compare first pages, deep jumps, allocations and writes.
- [Replace a query provider](query-providers.md) covers vector selection, ordered traversal, DI registration, access scopes, quotas and execution measurements.
- [Store long strings](storage-text-search.md#compression-and-lazy-access) covers compression, lazy getters, protected indexes and migration.
- [Understand compiler errors](indexed-filters.md#ide-build-and-runtime) explains which conditions need an index and where to apply a client filter.
- [Track edits and skip unchanged saves](unchanged-saves.md) covers `IsChanged`, single-object persistence, undo, batch filtering and revision checks.
- [Queue independent saves](repository-write-queue.md) covers bounded submission, durable confirmation and shutdown.
- [Share scalar values](scalar-envelope-processing.md) describes how to avoid repeated property reads during embedded writes and full object decoding during eligible embedded and TCP operations.

## Start with a security question

[JWT and Keycloak](guide/jwt.md) · [Username and password](guide/password.md) · [User, family or tenant isolation](guide/scope.md) · [Encryption](guide/encryption.md)

## Existing applications

[All preview changes](preview-history.md) · [Upgrade from preview.23](#preview24) · [27 December performance report](tcp-comparison-20261227.md) · [Cache results](tcp-comparison-20261227.md#caches)

## Reference by topic

Use this reference when you already know which part you need.

[Preview.25](preview25-release-notes.md) · [Preview.24](#preview24) · [Indexes and query planning](#indexes-and-query-planning) · [Architecture and application design](#architecture-and-application-design) · [Storage, caching and recovery](#storage-caching-and-recovery) · [Authentication and data protection](#authentication-and-data-protection) · [Networking and synchronization](#networking-and-synchronization) · [Testing and performance](#testing-and-performance) · [Licensing](#licensing) · [Earlier releases](#earlier-releases)

## Preview.24

[Preview.24 on NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.24) · [Earlier walkthrough](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/guide/getting-started.md) · [Upgrade guide](preview24-release-notes.md) · [Release verification](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview24-validation.md) · [Earlier releases](#earlier-releases)

**Moving from preview.23?** Synchronize pending edits and back up stores and keys.
[Check existing data](current-runtime.md) before opening it with the new packages.
[Upgrade TCP clients and hosts together](preview24-release-notes.md#upgrade-from-preview23).
See [record batches and tracing](record-batches-and-tcp-tracing.md) and
[partial migration availability](storage-migration-admission.md).

<details>
<summary>Existing .NET projects and quick references</summary>

| I want to… | Start here |
| --- | --- |
| Use a contract in an existing project | [Project setup](getting-started.md) · [Multiple implementations of one interface](polymorphic-storage.md) |
| Filter by indexed fields and refine the response locally | [Repository filters, client LINQ and build errors](indexed-filters.md) |
| Pick an index or find out why a search scans | [Index modes, examples and defaults](indexes.md) · [Inspect the plan](indexes.md#check-what-a-search-can-do) |
| Run an embedded database | [Configuration](configuration.md) · [SegmentCore](segment-core-storage-provider.md) · [Atlas](atlas-storage-provider.md) · [Memory](memory-repository.md) |
| Connect to a server | [TCP repository](tcp-repository.md) · [Sign in with a database account](native-account-authentication.md) · [JWT and Keycloak](jwt-authentication.md) |
| Separate one person's data from another's | [User, membership and shared access](repository-access.md) · [Data access policies](data-access-policies.md) |
| Design interfaces and explore records or reports | [Run Interface DB Designer](studio.md) · [Page caches and reporting groups](cache-and-groups.md) · [Local analytics](analytics.md) |
| Compare network and cache performance | [Database comparison](tcp-comparison-20261227.md#throughput-across-databases) · [Cache comparison](tcp-comparison-20261227.md#caches) · [Measurement tables](measurements/2026-12-27/README.md) |
| Tune reads under load | [Read execution policies](read-execution-policy.md) · [Short waits for a busy TCP scope](tcp-transport.md#short-waits-for-a-busy-scope) |

</details>

## Indexes and query planning

An index narrows the list of records to inspect. The repository still checks the full condition. Choose the **search modes**, the **in-memory implementation** and the **restart policy** independently.

| Decision | Guide |
| --- | --- |
| Look up a record by ID, storage key or property | [Pick the right lookup](indexes.md#pick-the-right-lookup) |
| Support equality, ranges, prefixes, suffixes or substrings | [Choose modes per property](indexes.md#choose-modes-per-property) · [Search algorithms](search-index-strategies.md) |
| Add or remove an index on existing data | [Four steps on File, SegmentCore and Atlas](indexes.md#change-an-index-on-an-existing-store) |
| Combine indexed conditions with other .NET expressions | [Query planning and fallbacks](query-planning.md) · [Follow a search from the host to the app](indexes.md#follow-one-search-from-the-host-to-the-app) |
| Choose which searches the host can run | [Server-side search](tcp-repository.md#server-side-search) · [Projected index reuse and its limits](tcp-projected-index-reuse.md) |
| Weigh startup time against write cost and memory | [When a restart copy helps](indexes.md#decide-which-cost-to-optimize) · [Where state lives](indexes.md#where-state-lives) |
| Search large strings by words, exact value or similarity | [Compress a story, protect its index and group the results](storage-text-search.md) |
| Rebuild at startup or save a local copy in the background | [Restart options](indexes.md#decide-where-the-live-index-and-restart-copy-belong) · [Catalogs and encrypted checkpoints](local-search-indexes.md) |
| Replace an algorithm or resident storage through DI | [Factory contracts](indexes.md#replace-one-part-at-a-time-with-di) · [Use one interface in two databases](indexes.md#use-the-same-interface-in-two-databases) |
| Link independent local stores | [Relationships, joins and existence queries](relationships.md) |

## Architecture and application design

- [Why InterfaceDB](why-interfacedb.md), [product comparisons](product-positioning.md) and [implemented features](features.md) explain when the model fits.
- [Architecture](architecture.md), the [source namespace hierarchy](namespace-hierarchy.md), [core and storage modules](engine-modules.md) and [dependency injection and lifetimes](dependency-injection-lifetimes.md) explain how to compose providers.
- [Envelope revisions](envelope-revisions.md) covers identity and stale writes. [Retained editing](retained-editing.md) and [conflict resolution](conflict-resolution.md) cover edits based on older versions.
- [Repository notifications](repository-notifications.md), [injecting a local handler](repository-notifications.md#inject-a-local-handler) and [notification design](repository-notifications-design.md) cover subscriptions and delivery.
- [The core package](../Idb.Libraries/README.md) and the [console application](../InterfaceDb.ConsoleApp) provide working examples.

## Storage, caching and recovery

- [Blocks and OrderedTree experiments](ordered-tree-and-blocks.md) compares the two opt-in storage engines with SegmentCore and Atlas, including durability checks and the costs of random updates. The [initial Blocks measurements](block-storage-experiment.md) are retained as a baseline. See [concurrent reads and writes](block-concurrency.md) for the File comparison, read limits and consistency guarantees.
- [Serializer configuration](serializer-configuration.md) and [Protobuf](protobuf-serialization.md) cover the default MessagePack path and the optional serializer.
- [Transaction management](transaction-management.md) explains commits, pending deletes, rollback and synchronization. [Index placement](index-placement.md#choose-when-to-update-the-index) covers consistency options.
- [SegmentCore transactions](segment-core-transactions.md), [compaction and maintenance](compaction-maintenance.md) and [storage optimizations](storage-fast-paths.md) explain commit and recovery behavior.
- [Choose where to cache](memory-repository.md#choose-where-to-cache) and [deliver batches](memory-repository.md#batch-delivery) explain memory repositories and their backing stores.
- [Contract migrations](migrations.md) change the stored model. [Storage migration](storage-migration.md) moves data between providers. See [writable partial availability](storage-migration-admission.md) and [retiring a migration](storage-migration-retirement.md) before cleaning up.
- [Storage, indexing and performance](storage-indexing-performance.md) and [telemetry](telemetry.md) cover measurement, including [index restores and rebuilds](telemetry.md#measuring-index-behavior).

## Authentication and data protection

- [Security boundaries](security.md), [scoped encryption and key migration](scoped-encryption.md) and [rollback protection and maintenance](security-maintenance.md).
- [Login per TLS connection](native-account-authentication.md#optional-login-per-tls-connection), [protected TCP record access](tcp-record-access.md) and [choosing an access policy for performance](data-access-policies.md#choosing-a-policy-for-performance).
- [Policy selection experiment](../experiments/AccessPolicySelection/README.md), [policy validation and costs](access-policy-production-20261028.md), [paging review](policy-paging-review-20261028.md), [native account checks](native-account-validation-20261029.md) and [security checks](security-validation-20261214.md).

## Networking and synchronization

- [TCP transport](tcp-transport.md), [reusing a connection](tcp-repository.md#reusing-a-connection) and [connection recovery](tcp-connection-reliability.md) cover client and host operation.
- [Local and remote repositories](local-remote-repositories.md), [server-managed setups](server-managed-setups.md) and [peer replication](peer-replicated-repository.md) describe where records live and how devices catch up.
- [Network managers](network-managers.md) covers direct connections, relays, dynamic servers and handovers.

## Testing and performance

**[1 January 2027 · Planner, journal and TCP search](performance-results.md#planner-journal-and-tcp-search)** covers range grouping, Titan journal verification and temporary client indexes. Use the [profiling guide](performance-profiling.md#time-and-space-complexity) to compare execution time, peak memory, allocations and bytes transferred.

**[27 December 2026 · Database and cache performance](tcp-comparison-20261227.md)** compares single-client latency, concurrent throughput and cache persistence on 10,000 records. See [what changed since 25 December](tcp-comparison-20261227.md#changes-since-25-december), [the CSV tables](measurements/2026-12-27/README.md) and the [performance archive](performance-archive.md).

These are development runs. Use [release verification](preview24-validation.md) for the published package checks. The [results index](performance-results.md) groups studies by workload and date.

- **Run your own checks.** [Integration tests](../InterfaceDb.IntegrationTests), [benchmark profiles](benchmark-profiles-20261213.md), [benchmark and stress gate](production-benchmark-gate.md) and [profiling](performance-profiling.md).
- **TCP and indexes.** [25 December concurrency tests](tcp-comparison-20261225.md), [24 December single-client tests](tcp-comparison-20261224.md), [record identity overhead](tcp-record-identity-20261223.md), [protected record timings](tcp-record-performance-20261220.md), [projected searches](tcp-projected-search-measurements.md), [indexed reads](indexed-reads-20261212.md) and [memory tuning](memory-cache-tuning-20261223.md).
- **Embedded comparisons.** [RadixForge and SQL](radixforge-sql-20261221.md), [December SQL results](performance-sql-20261212.md), [.NET runtimes](dotnet-runtime-performance-20261220.md), [serializer performance](serializer-performance-20261212.md), [Protobuf and SQL](performance-protobuf-sql-20261104.md) and [Protobuf verification](protobuf-validation-20261104.md).
- **Storage checks.** [Module boundaries](engine-modules-validation.md), [revision qualification](envelope-revisions-qualification.md), [December follow-up](review-followup-20261212.md), [October follow-up](review-followup-20261020.md) and [preview.12 storage corrections](storage-correctness-upgrade.md).
- **Earlier measurements.** [Cache reads](cache-read-profile-20261021.md), [October baseline](performance-baseline-20261020.md), [October SQL comparison](performance-sql-20261020.md), [proposal review](performance-proposal-review-20261020.md), [SQLite diagnosis](interfacedb-sqlite-performance-diagnosis.md), [telemetry](telemetry-performance-20261019.md), [notification delivery](repository-notifications-performance-20260905.md), [parallel delivery](repository-notifications-parallel-performance-20260905.md) and [preview.6](performance-preview6-20260905.md).
- **Engine research.** [Storage engine plan](object-native-storage-engine-plan.md), [initial object log](object-log-phase-zero-results.md), [NVMe prototype](object-log-nvme-prototype-results.md), [SegmentCore prototype](segment-core-prototype-results.md) and [SegmentCore stress results](segment-core-adversarial-results.md).

## Licensing

See the [file notices and exceptions](../NOTICE.md) for source paths and historical material.

See [licensing and attribution](licensing.md) for the [source-available license](../LICENSE),
MIT components, agent and MCP use, UI credit and managed database services.
Previously published MIT versions, including preview.24, keep their original terms.

Choose the modules you need and use matching versions. [Sponsorship](../SPONSORING.md) is voluntary. Maintainers can review [sponsorship setup](sponsorship-setup.md) and the [release process](releasing.md).

See the [roadmap](roadmaps.md) for [remaining work](roadmaps.md#remaining-work), [connection pooling proposals](roadmaps.md#proposed-tcp-connection-reuse-and-optional-pooling) and [Studio and analytics plans](roadmaps.md#studio-and-embedded-analytics).

## Earlier releases

These guides describe their original releases. Check each relevant upgrade step when crossing several versions. Use the [current guide](preview25-release-notes.md) for installation.

| Version | Changes | Validation |
| --- | --- | --- |
| [Preview.23](preview23-release-notes.md) | Server-side search and protected TCP identity | [Checks](preview23-validation.md) |
| [Preview.22](preview22-release-notes.md) | RadixForge 1.2.0 | [Checks](preview22-validation.md) |
| [Preview.21](preview21-release-notes.md) | Separate engine and storage libraries, memory repositories and notifications | [Checks](preview21-validation.md) |
| [Preview.20](preview20-release-notes.md) | User and membership scopes, encryption and rollback protection | [Checks](preview20-validation.md) |
| [Preview.19](preview19-release-notes.md) | Relationships across local repositories | [Checks](preview19-validation.md) |
| [Preview.18](preview18-release-notes.md) | TCP discovery and optional Protobuf | [Checks](preview18-validation.md) |
| [Preview.17](preview17-release-notes.md) | All implemented modules available under MIT | [Checks](preview17-validation.md) |
| [Preview.16](preview16-release-notes.md) | File reads during deletes, migration leases and import notifications | [Checks](preview16-validation.md) |
| [Preview.15](preview15-release-notes.md) | Context-bound fields and host-owned remote revisions | [Checks](preview15-validation.md) |
| [Preview.14](preview14-release-notes.md) | Connection recovery, diagnostics and database accounts | [Checks](preview14-validation.md) |
| [Preview.13](preview13-release-notes.md) | Tenant and group access policies | [Checks](preview13-validation.md) |
| [Preview.12](preview12-release-notes.md) | Storage correctness, committed cache reads and telemetry | [Checks](preview12-validation.md) |
| [Preview.11](preview11-release-notes.md) | TCP, authentication and shared serialization | [Checks](preview11-validation.md) |
| [Preview.10](preview10-release-notes.md) | Subscription readiness, version reporting and migrations | [Checks](preview10-validation.md) |
| [Preview.9](preview9-release-notes.md) | Source security changes and ciphertext upgrades, shipped in preview.10 | — |
| [Preview.8](preview8-release-notes.md) | Expanded package documentation | — |
| [Preview.7](preview7-release-notes.md) | Revision checks and stale-write handling | — |
| [Preview.6](preview6-release-notes.md) | Object materialization, batched reads and index maintenance | — |

[Back to Getting started](guide/getting-started.md) · [Choose another topic](guide/topics.md)
