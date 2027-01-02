<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Protect stored data

[InterfaceDB](../../README.md) › [Getting started](getting-started.md) › [Security](security.md)

The first order example uses unencrypted File storage. Sign-in and TLS do not enable encryption of the stored files. Choose protection before you put real records into the example.

## Choose the smallest useful boundary

| Goal | Start here |
| --- | --- |
| Protect the complete stored record | [Whole-envelope encryption](../security.md#whole-envelope-encryption) |
| Protect selected properties | [Field encryption and indexes](../security.md#field-level-encryption-and-indexes) |
| Separate keys per approved dataset | [Scoped encryption keys](../scoped-encryption.md) |
| Detect replacement by an older valid record | [Optional independent rollback protection](../security-maintenance.md#detecting-a-replay-at-the-same-key) |

## Plan a change before opening existing files

Back up the records and required keys. Protect keys separately and test a restore. Use the migration procedure for your existing data. By default, encrypted fields stay out of ordinary indexes. In preview.25, explicit [protected index consent](../storage-text-search.md#search-protected-fields-deliberately) can expose searchable terms, values or vectors in authorized memory. Review index and decrypted getter caching separately.

A protected TCP edit, an encrypted file and a rollback check address different risks. Choose each according to your deployment.

## What would you like to do next?

- [Register key providers](../security.md#key-providers)
- [Upgrade an existing dataset](../scoped-encryption.md#upgrade-an-existing-store)
- [Test recovery](../scoped-encryption.md#recovery-and-verification)
- [Understand protected remote edits](../tcp-record-access.md)
- [Change existing data safely](migrate.md)

---

[Choose another topic](topics.md) · [Getting started](getting-started.md) · [Compare features](../../README.md#compare-features)
