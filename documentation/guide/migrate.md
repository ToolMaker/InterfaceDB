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
| Only the package version changes | [Preview.22 to preview.23](../preview23-release-notes.md#upgrade-from-preview22) |

## Before changing providers

Configure the source and destination explicitly and test the move on a copy. Verify the count, revisions, identities and encrypted values. Keep the original data until completion is verified. Use the separate repair and retirement procedures for incomplete and legacy data.

## Upgrading a protected TCP host

Synchronize pending changes first, upgrade the client and host together and plan for the host signing key. Existing preview.22 record files do not need conversion for preview.23. Rebuild extensions that assign record identities.

## What would you like to do next?

- [Inspect the running version](../migrations.md#inspect-the-running-baseline)
- [Repair legacy records](../storage-migration-legacy-repair.md)
- [Retire migration configuration](../storage-migration-retirement.md)
- [Restore a backup](../security-maintenance.md#restoring-a-backup)
- [Read all 23 preview entries](../preview-history.md)

---

[Choose another topic](topics.md) · [Getting started](getting-started.md) · [Compare features](../../README.md#compare-features)
