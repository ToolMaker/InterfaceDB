<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Change an existing database

[InterfaceDB](../../README.md) › [Getting started](getting-started.md)

Identify what is changing before choosing a migration. Keep a tested backup of records, metadata and required keys before any conversion.

| Change | Next guide |
| --- | --- |
| A new version of the C# interface | [Contract migration](../migrations.md) |
| File data should move to SegmentCore | [Storage migration](../storage-migration.md) |
| A property needs a different index | [Change an index on an existing store](../indexes.md#change-an-index-on-an-existing-store) |
| A serializer changes its format | [Format migration](../serializer-configuration.md#format-changes-and-migrations) |
| The encryption key or scope changes | [Key migration](../scoped-encryption.md#upgrade-an-existing-store) |
| Upgrade from preview.24 | [Preview.25 checklist](../preview25-release-notes.md) |
| Upgrade to preview.24 | [Format requirements and cutover](../current-runtime.md) |

## Before changing providers

Configure the source and destination explicitly and test the move on a copy. Verify the count, revisions, identities and encrypted values. Keep the original data until completion is verified. Use admission and retirement policies for staged transfers. Unsupported formats require the original environment.

## Upgrading a protected TCP host

Synchronize pending changes first, upgrade the client and host together and plan for the host signing key. Verify the current wire and storage requirements on an isolated copy. Rebuild extensions that assign record identities.

## What would you like to do next?

- [Inspect the running version](../migrations.md#inspect-the-running-baseline)
- [Keep available records writable during migration](../storage-migration-admission.md)
- [Retire migration configuration](../storage-migration-retirement.md)
- [Restore a backup](../security-maintenance.md#restoring-a-backup)
- [Read all 23 preview entries](../preview-history.md)

---

[Choose another topic](topics.md) · [Getting started](getting-started.md) · [Compare features](../../README.md#compare-features)
