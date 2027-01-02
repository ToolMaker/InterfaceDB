<!--
Copyright (c) 2027 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB 1.0.0-preview.25

[First order](guide/getting-started.md) · [Choose packages](engine-modules.md#what-to-install) · [API changes](current-source.md#upgrade-an-existing-project) · [NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.25) · [Release verification](preview25-validation.md) · [Previous versions](preview-history.md)

This .NET 10 preview brings tracked edits, searchable text and vectors, paged results and local reports to the package set. **Rebuild applications, providers and hosts together.** The namespace changes break existing source and binary references. Test with a new store or an isolated copy before touching working data.

## Before upgrading from preview.24

1. **Review the new terms.** The two standalone packages `InterfaceDB.Core.Abstractions` and `InterfaceDB.Storage.Abstractions` use MIT. The other 18 packages carry the [InterfaceDB Source-Available License 1.0](../LICENSE). Section 1A identifies MIT portions, including the sample code. Earlier MIT releases retain their original terms. Check [UI credit, distribution and hosting](licensing.md) before shipping an application.
2. **Protect existing data.** Drain pending writes and synchronize devices with the previous software. Keep the original binaries, keys, metadata, settings and a verified backup of the complete store. Review the [preview.24 format prerequisites](current-runtime.md) if upgrading from earlier versions. Preserve the original type names and contract identities where required. Exercise reads, edits, deletions, index recovery and a restart against a copy. Restore the original environment if a check fails.
3. **Update all referenced packages to `1.0.0-preview.25`.** The [20-package inventory](../Scripts/PackageProjects.json) adds `InterfaceDB.Analytics` and `InterfaceDB.Serialization.MessagePack`. The latter installs automatically with the main package. Rebuild custom formatters against MessagePack 4 and verify that the [serializer and allowed types](serializer-configuration.md) can read your data. The built-in typed envelope remains IDB6. Keep Protobuf registrations explicit. Align direct RadixForge references with the engine dependency.
4. **Update imports.** Use `InterfaceDB.Contracts` for stored interfaces and attributes, `InterfaceDB.Repositories` for repository calls and registration, and `InterfaceDB.Engine.Storage` for storage policy. See the [namespace map](namespace-hierarchy.md) for the other modules. Several assembly file names remain unchanged. Remove obsolete DLL references and rebuild plug-ins.
5. **Review each predicate.** Declare indexes on fields used by repository filters. Supply an expression the planner can inspect. Apply custom client logic with LINQ on the returned values. A local filter after a page can leave fewer than a page of matches. Use a repository filter when the condition must affect ranking or page size. See [compiler diagnostics and examples](indexed-filters.md).
6. **Upgrade TCP endpoints together.** Confirm permissions, storage settings and protocol capabilities on both sides. Test as separate users, including access denials. In a local and remote setup, a local acknowledgement can precede synchronization. Reconcile writes made after the backup before rolling back.

## What to try

| Task | Changes in this preview |
| --- | --- |
| Edit one record | Check `IsChanged` and call `PersistChangesAsync()` to submit a pending edit. Inspect `Exception`, `WasSkipped` and `WasStored`, then retain the accepted entity. The default Boolean tracker can reload on `RejectChangesAsync()`. See [tracking limitations and alternatives](unchanged-saves.md). |
| Search a catalogue | Combine [full-text, vector and scalar searches](storage-text-search.md) with one eligibility filter. Inspect the evidence for each match or select groups before converting the result to a collection or dictionary. Supply an embedding model for vector search. [Vector providers](query-providers.md) and ranking are separate choices. |
| Navigate results | Use [QueryPageAsync](query-pages.md) with continuation tokens or a page number. Configure [index strategies and the combined page](pagination-strategies.md) separately when needed. Leave paging off for an ordinary query. |
| Limit access | Review [query permissions](query-access.md) and field visibility separately. The query policy can reject a search on a restricted field. Protected indexes require [deliberate configuration](storage-text-search.md#search-protected-fields-deliberately). |
| Keep related data consistent | Review [commit, rollback and delete behaviour](transaction-management.md) and [index placement and recovery](index-placement.md). Deleting a related object removes its match. The referring object survives. Independent replicas may catch up later. |
| Report locally | Register [local analytics](analytics.md) for selected reports over authorized, indexed data. This package does not ship a standalone remote analytics server. |

## What a successful write means

Use the [write settings](configuration.md#choosing-when-a-save-returns) to choose the physical path and the acknowledgement independently.

- Journaled Atlas and SegmentCore keep their usual flush guarantees by default. File follows its durability policy. Choose `AfterFlush` when a File write needs durable confirmation. Memory alone has no disk guarantee.
- `PreferDirect` requests direct I/O for eligible operations. A provider can use buffered I/O where needed. The path does not determine when a write becomes durable.
- `AfterWrite` is an explicit choice for data that can tolerate loss. A successful save can disappear after a crash or power failure. For providers with a commit barrier, await the saves and call `FlushCommitsAsync()` on the same open store for later confirmation. File has no group flush. Check [remote acknowledgement requirements](tcp-repository.md#when-a-remote-save-succeeds) before enabling early replies.

## Source tools and evidence

[Interface DB Designer](studio.md) scans a C# folder, lets you explore namespace branches and shows relationships between selected declarations. Designer and the experimental Titan and Orion projects remain separate from the 20 runtime packages.

The [earlier measurements](performance-results.md) describe their original builds and settings. This preview makes no new throughput or relative performance claim. See the [release checklist](releasing.md) for qualification and package verification.
