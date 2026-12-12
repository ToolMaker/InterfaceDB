# December review follow-up

12 December 2026 · Windows · .NET SDK 10.0.403 · Release · base `8381d5e`

This report covers the [15 items in the December review](roadmaps.md#preview18-security-correctness--performance-review--12-december-2026)
and the second set of independently reproduced issues. Two findings overlapped.
These changes are in source after preview.18. They have no published package version yet.

## Upgrade checks

1. Check native managed-account grants for [reserved claim names](native-account-authentication.md#management-session-validity-and-operating-limits).
   This includes the short name `role`. Affected accounts need their custom claims
   renamed before upgrading. Custom relay validators must supply exactly one nonblank
   issuer and subject, each at most 1,024 characters.
2. Check [Protobuf envelope limits](protobuf-serialization.md#envelope-validation-after-preview18)
   for unusually large metadata. The wire field numbers remain the same.
3. The default local/remote restart behavior and peer metadata formats remain available.
   [Persistent cache freshness](local-remote-repositories.md#cache-freshness-across-restarts)
   and [incremental or encrypted peer metadata](peer-replicated-repository.md#optional-metadata-encryption-and-incremental-allocation-history)
   are separate opt-ins. Keep the ledger, keys, cache and backup policy consistent.
4. SegmentCore defaults to 128 simultaneous read leases and at most 128 open segment
   read handles per reader. Size this using `SegmentCoreReadOptions.MaximumOpenReadHandles`.
   The property was the only SegmentCore public API addition in this review.
   The [subsequent performance work](performance-sql-20261212.md) also exposes
   `SegmentCoreStore.ContainsKeyAsync` for committed key checks.
   The on-disk storage format, durability mode and encrypted field context stay unchanged.

## Correctness

| Reference | Behavior verified |
| --- | --- |
| BUG-18A | Guarded optional values and null member chains can fall back to predicate evaluation. Searches agree with scans when the value is absent or present. |
| BUG-18B | A composed query by concrete implementation reads encrypted proxy values into a detached object. An unsaved change cannot alter a later read. |
| BUG-18C | The host checks atomic batch capacity with the server clock included. An oversized batch returns `LimitExceeded` before mutation, leaves the clock untouched and keeps the connection usable. The tests cover slot count and aggregate bytes. A post-dispatch failure can still have an unknown outcome. |
| Merged capacity | An over-limit union fails synchronization before uploading, pruning or acknowledging. The local edit remains readable and the server keeps its record. |
| Assignable types | File queries and indexed searches on File, SegmentCore and Atlas include derived-interface matches before and after reopening. Exact implementation indexes are used for sealed types. Other implementation queries may scan to include every assignable type. |
| Remote-first predicates | Application filters see the selected committed copy after reconciliation. An obsolete cache value cannot reject a valid online result. |
| Retrying initialization | A failed open of a partially read journal or registration ledger leaves a clean retry path. The directory remains bound to its original scope. |

## Security and resource handling

| Reference | Implementation |
| --- | --- |
| SEC-01 | Per-username and socket-address budgets supplement the provider-wide login limit. Authenticated maintenance has a separate allowance. All operations share the password-work concurrency cap and bounded waiting queue. |
| SEC-02 | Reserved native claims and the internal prefix use case-insensitive comparison at provisioning and login. The short name `role` is reserved for consistency. Only the configured role URI determines native role membership. |
| SEC-03 | The reader checks each encrypted field before adding it, enforces metadata and collection limits, rejects missing ciphertext and skips large bodies on revision inspection. |
| SEC-04 | The relay requires the same single, bounded issuer and subject as native account identity selection. A failed check returns `Unauthorized`. |
| SEC-05 | Encrypted getters apply MessagePack's untrusted-data settings. Three-way merge validates the actual wrapped implementation without resolving a type from stored text. |
| SEC-06 | SegmentCore retires idle handles in least-recently-used order and retains active leases. Atlas recycles commits after publication and retirement, through the minimum safe retained checkpoint floor. Tests verify recycling and reopened transaction values. |
| Peer state | Journals, registrations, allocation ledgers and file cursors use durable publication. Optional encrypted state binds metadata to the scope and filename. An injected failure after ledger replacement recovered the assignment and preserved same-principal deduplication. |
| Access and freshness | The application session guard still runs on cache hits. A separately configured durable refresh marker can prevent stale fallback across disposal and reopen. It costs a file publication and may require connectivity before local reads resume. |

## Matched checks

The same synthetic operations ran in Release on Windows. These figures measure calls,
managed allocations, outcomes and bytes. They do not estimate elapsed-time savings, TLS
packets or writes to the physical drive. The TCP measurements used loopback and ordinary
authentication. The ledger comparison used plaintext metadata with identical publication
barriers for both modes.

| Workload | Before | After |
| --- | ---: | ---: |
| PERF-18A, one remote-first update at 32 records | 3 enumerations, 99 entries | 1 enumeration, 33 entries |
| PERF-18B, managed bytes per revision read of a 1,052-byte envelope | 1,320 | 208 |
| PERF-18B, managed bytes per revision read of a 65,566-byte envelope | 65,832 | 208 |
| PERF-18C, planner exceptions over three cross-property searches | 15 | 0 |
| PERF-18D, contextual encryption / decryption calls on one multiple-cardinality TCP insert | 3 / 1 | 2 / 0 |
| PERF-18E, stream writes per small peer frame | 3 | 1 |
| PERF-18F, disjoint merge with 180 unchanged dictionary entries | Comparison budget exceeded | Merged both edits |
| Peer reopen, mapper key calls at 16 / 32 / 64 records | 152 / 560 / 2,144 | 16 / 32 / 64 |
| Cumulative JSON bytes for 256 ledger assignments | 9,330,094 in legacy mode | 1,200,238 in incremental mode |

Revision allocation checks used 20 warm-up calls and 100 measured calls per size.
An additional merge test covers 512 dictionary entries. A compaction test inserts an
unrelated prefix during the first pass and asserts three total records copied for three
keys, with all three readable after reopen. Cold Atlas counts avoid sorting and record
tuples while resolving overlapping keys and tombstones. Subsequent counts reuse a
current snapshot. The delta path builds one set of deleted keys and sorts changed
records once before paging.

### Decisions that protect existing behavior

- The typed TCP write still loads **one bounded snapshot** under an authenticated
  operation lease. Skipping that snapshot requires another way to validate the
  logical key, revision floor, duplicate identities and capacity. Local point reads
  reuse the validated key mapping. Predicates always receive detached values.
- An exposed memory buffer supports direct revision inspection. Other streams still
  need bounded pooled storage to validate the complete envelope. Pooled frame bytes
  are cleared after the asynchronous write finishes.
- Each insertion binds its encrypted fields after choosing the physical key. Nonces
  remain fresh. Native AES handles stay per operation and proxy ciphertext is
  regenerated on save. The measurements did not justify retaining keys across rotations
  or trusting a mutable proxy's old ciphertext.
- Write policies still receive isolated data. Removing ownership copies across custom
  application and storage boundaries would allow a retained reference to change a
  validated request. Large peer payloads use a separate body write to bound copying.
- Existing ledger directories keep their format. The new mode retains all assignments,
  including deduplication history, and rewrites at most 32 at a time. It trades lower
  rewrite volume for more files on reopen. No automatic history conversion or pruning
  occurs.

## Validation and remaining qualification

The last complete runs of the eleven projects in `Scripts/TestProjects.json` produced
**1,784 passes, 13 platform skips and zero failures**. The integration executable
passed 50 checks. Two separate review runs completed 22 and 14 cases. Some cases
record observations, so the repository also includes regression assertions.
The public source check covered 44 projects. The Release solution build, benchmark
materialization checks and quick SegmentCore pilot passed. The pilot verified 2,100
records through compaction, checkpoint, online backup, reopen, restore and index rebuild.

One earlier managed File notification wait timed out during overlapping suite runs.
Five repeats across all three providers passed 15 of 15 cases. The subsequent managed
transport suite passed 365 of 365. The 15-second deadline remains unchanged. The test
now surfaces callback failure, last observed value, connection state and subscription
counts. The original timeout remains unexplained.

No package was published during this pass. Run the package-consumer and cross-platform
release checks for the next candidate. Live Keycloak, Docker, mobile devices, sustained
application load and physical power loss were outside this Windows run. The existing
stable-release gates still apply.
