<!--
Copyright (c) 2027 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Transaction management

Suppose you change a customer's surname from Gunning to Smith. After a successful save, a new authorized search on the same repository can find Smith. The old name no longer matches that customer. Turning application notifications off does not turn index maintenance off.

## What a caller sees

| Outcome | Effect on records and searches |
| --- | --- |
| A save or delete is pending | Other readers can still see the previously committed record. A search that overlaps the change may wait or ask the caller to retry. |
| Commit succeeds | The new values become searchable on the committing endpoint. A deleted record disappears from ordinary searches. |
| The write is refused before commit or the transaction rolls back | The previous record and its matches remain valid. A new record never becomes visible. A separate index may need repair before the next search can complete. |
| The connection drops during commit | The outcome may be unknown. Reconnect and check the stored record before deciding whether to retry. |

Think of a **pending delete** as a temporary soft delete within the transaction. If it rolls back, the record remains available. After commit, treat it as deleted. This gives no promise of undelete, a recycle bin or immediate physical erasure.

A relationship and an index have different effects. Deleting a customer removes that customer's search matches. Existing orders still contain their customer references. A fresh [relationship query](relationships.md) no longer pairs those orders with the deleted customer. There is no automatic cascade to the orders.

## Choose the scope

- **One repository.** Use its supported atomic batch or explicit transaction when several changes must succeed together. Separate save calls can commit independently. File operations commit one record at a time. A failed file batch can therefore leave some changes committed.
- **An index stored elsewhere.** Choose [how the index participates](index-placement.md#choose-when-to-update-the-index). Use `Transactional` when the source must refuse a write if the private index cannot accept it. Choose `Eventual` when local work must continue through a destination outage. The default `Validated` checks the index when used.
- **Replicas and independent repositories.** Each endpoint commits independently. Another replica may show the previous value until synchronization. Coordinating an index does not extend an application transaction to other business records or replicas.

## Handling interruptions

Search through the registered repository or placed index. [Automatic index repair](indexes.md#what-happens-to-a-stale-match) can remove a verified stale match or restore a committed value. A repair never commits or rolls back an application write. A placed index can still report `IndexChangedException`, and a relationship query can report `RelationshipConcurrencyException` after its retries are exhausted. Limit retries to the **query**. If the destination remains unavailable, surface the error.

A failure after storage committed can leave the record saved even if an index needs recovery. Ordinary filters may still work when the records remain readable. A search that needs the affected index can fail until recovery. Reopen the owner and [validate the indexes](local-search-indexes.md#choose-a-recovery-strategy). For a separately stored index, call `SynchronizeAsync()` to check readiness and report any remaining error.

For provider-specific guarantees see [local and remote writes](indexes.md#when-a-transaction-updates-indexes) and [SegmentCore transaction scope](segment-core-transactions.md#isolation-and-scope-boundaries).
