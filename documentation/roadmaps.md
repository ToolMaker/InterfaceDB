<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB Roadmap

## Preview.24

[Preview.24](preview24-release-notes.md) adds ordered record reads, opt-in TCP and
storage phase timings and bounded concurrent updates for eligible shared stores.
Use the [diagnostics guide](record-batches-and-tcp-tracing.md) to measure a workload
before changing concurrency settings. A new cross-database stress comparison is pending.

## Preview.23

[Implemented in preview.23](preview23-release-notes.md) are typed server search, reuse of one idle connection per repository, opt-in connection login, protected record protocol v2, batched reads, [replaceable indexes](indexes.md) and [local restart copies](local-search-indexes.md). Shared connection pools remain a separate proposal. The [network results](tcp-comparison-20261224.md) identify the next performance questions.

## Preview.22

[Preview.22](preview22-release-notes.md) updates the indexing dependency to RadixForge 1.2.0.
The [benchmarks](radixforge-sql-20261221.md) identify smaller insert batches and slower
individual calls during sustained updates as areas for further profiling.

## Preview.21 and project direction

[Preview.21](preview21-release-notes.md) separates the [managed core and storage modules](engine-modules.md).
We plan to move engine development to Rust. The long-term support policy for this C# repository
remains undecided. We have set no retirement date. Preview.21 uses .NET 10 and requires no Rust installation.
The module map describes the proposed layout. Future compatibility and migration plans remain open.
See [the published packages and verification results](preview21-validation.md).

## Preview.20

[Preview.20](preview20-release-notes.md) adds [account and membership access](repository-access.md),
separate managed caches on shared devices, [scoped keys and resumable migration](scoped-encryption.md),
and the [December storage and release safeguards](security-maintenance.md).
Enabling a new access boundary or key policy on existing data requires a planned upgrade.
See [the published packages and verification results](preview20-validation.md).

## Remaining work

| Priority | Work to complete |
| --- | --- |
| Stable 10.0.0 | Retain an [acknowledged-write physical power-cut result](#stable-10-release-gate). Define the supported platforms, run a representative application soak and repeat the 10k/100k gate on another Windows machine. |
| Platform qualification | Test actual Windows volume exhaustion and qualify the intended filesystems. Add macOS coverage and verify Android and iOS on device, including offline reconnect, migration and key access. |
| Operations | Run provider recovery drills, improve repair reports, correlate traces with logs, evaluate key vaults and device keychains, and decide whether field profiles need independent keys. |
| Performance | Measure first-use index build time, full-object range reads and post-edit searches across larger stores. Evaluate adaptive Atlas tuning, hardware profile detection and [TCP connection reuse under load](#proposed-tcp-connection-reuse-and-optional-pooling) without changing isolation or durability. |
| Studio and analytics | Try [record caches and single-interface reporting](cache-and-groups.md). Use [local analytics](analytics.md) or review [remote reporting plans](#live-analytics-proposal) and [later linked reports](#checks-for-the-first-report). |
| Future capabilities | gRPC hosting, serializer-independent contract upgrades, historical migration stage reclamation under explicit ownership rules, additional search families and large-store index rebuild strategies. |

The [security checklist](#pre-stable-security-hardening) records the implemented controls.
Platform qualification remains separate. Performance experiments, analytics and future
capabilities are outside the stable release gate unless explicitly brought into scope.

## Preview.19

[Preview.19](preview19-release-notes.md) adds [linked local reads](relationships.md)
through attributes and explicit DI. Independent repositories retain their own keys,
versions and writes. This preview also includes the [December review fixes](review-followup-20261212.md)
and [matched performance profiles](benchmark-profiles-20261213.md).

<a id="open-issue-for-windows-file-storage"></a>

### Windows File storage fix in preview.21

The [preview.19 investigation](preview19-validation.md#known-windows-file-issue-during-peer-updates)
and [preview.20 check](preview20-validation.md#windows-file-peer-writes) reproduced
access denied when a peer overwrote a record held open by a reader.
[Preview.21 addresses this case](engine-modules-validation.md#corrections-found-during-validation)
by waiting for built-in readers on that path and bounding retries of the staged rename.
External readers can still block replacement. Persistent denials remain visible.

## Preview.17: unified MIT distribution

Preview.17 made the storage, authentication, transport, repository composition,
peer synchronization, migration and conflict-resolution modules available under MIT.
Those releases retain their terms. See [current source licensing](licensing.md), the
[preview.17 guide](preview17-release-notes.md) and [voluntary sponsorship](../SPONSORING.md).

gRPC, adaptive Atlas tuning, optional TCP pooling, historical stage reclamation and
broader device/power-loss qualification remain future work. This distribution change
does not implement them or weaken current correctness requirements.


## Preview.18: Protobuf serialization and TCP schema discovery

The optional [Protobuf envelope serializer](protobuf-serialization.md) is implemented
through the existing serializer abstraction and tested with File, SegmentCore, Atlas
and TLS TCP. Preview.18 makes it available as an optional package.
See the [preview.18 upgrade notes](preview18-release-notes.md).

The [measured comparison](performance-protobuf-sql-20261104.md) found smaller
Protobuf envelopes and higher encoding cost. MessagePack remains the default.
HTTP/2 gRPC hosting, serializer-independent contract upgrades and mobile/AOT
qualification remain separate roadmap items. The TCP host supports opt-in
[schema discovery](tcp-transport.md#optional-contract-descriptions) through a shared
descriptor interface.

## Preview qualification

[Preview.24](preview24-release-notes.md) follows preview.23. The optional serializer
package keeps the Protobuf dependency out of core and the default provider packages.
Release checks include the package inventory, Windows/Linux CI and a clean NuGet
consumer that writes, reopens and reads with the new package.

The [first stable package version](releasing.md#package-versioning) will be
`10.0.0` for .NET 10. Before release, decide on the support policy and freeze feature scope.
Retain the [physical power-cut gate](#stable-10-release-gate) and the
[pre-stable security checklist](#pre-stable-security-hardening).
Decide which platforms will be supported at launch and qualify those platforms with
a representative application soak. Fix release-blocking issues found during that
work before tagging stable. HTTP/2 gRPC hosting and Protobuf contract upgrades
need separate implementation and testing if they are included in the stable scope.

## Preview.18 Security, Correctness & Performance Review — 12 December 2026

**Status as of 12 December 2026** — All 15 items have an implementation or a documented
safety decision in the working tree based on `8381d5e`. See the
[validation report and measured results](review-followup-20261212.md) for the actual changes,
upgrade checks and remaining qualifications. The original findings and suggestions below
describe the reviewed baseline. A checked item means the issue has been addressed, including
cases where the implementation differs from the proposed fix. Publication is separate.

Every change below must preserve existing durability, isolated committed-copy reads, atomic batching,
context-bound encryption, strict revision checks, and server-owned authorization invariants. Performance
changes require matched before/after measurements with identical durability and isolation settings.

### Security hardening items

- [x] **SEC-01 (High — Auth Availability / DoS): Partition native password rate limiting**
  - **Files**: `InterfaceDB.Authentication/Accounts/LocalAccountAuthenticationProvider.cs` (`EnterPasswordWorkAsync`), `InterfaceDB.Authentication/Accounts/AccountContracts.cs` (`LocalAccountOptions`), `InterfaceDB.Transport/TcpStoreHost.cs`, `InterfaceDB.Transport/Accounts/TcpStoreHost.Accounts.cs`.
  - **Problem**: `_attempts >= _options.AttemptsPerMinute` (default `60`/min) is a single global fixed-window counter shared across all usernames, endpoints, and password operations (`AuthenticateAsync`, `CreateAsync`, `ChangePasswordAsync`). An unauthenticated client sending 60 bogus login or account-creation attempts exhausts the global quota in seconds and locks out all legitimate users and administrators with `RemoteErrorCode.Busy` for the remainder of the minute.
  - **Suggested fix**: Retain `_passwordSlots` as the global CPU/concurrency cap, and replace or supplement the global attempt counter with bounded per-normalized-username and per-remote-endpoint (or subnet) rate limiters so bogus floods cannot starve unrelated accounts. Reserve separate admission capacity for authenticated `ChangePasswordAsync` and administrative operations.
  - **Verification**: Add a regression proving that exhausting attempts for an unknown or targeted username returns `Busy` for that scope while an unrelated legitimate account still authenticates normally.

- [x] **SEC-02 (Medium — Claim Confusion): Make `ReservedClaim` matching case-insensitive**
  - **Files**: `InterfaceDB.Authentication/Accounts/LocalAccountAuthenticationProvider.cs` (`ReservedClaim`, `ValidateGrants`, `AuthenticateAsync`, `IsSessionValidAsync`), `InterfaceDB.Authentication/ProviderAuthentication.cs` (`GetAccountIdentity`).
  - **Problem**: `ReservedClaim` uses case-sensitive checks (`is` / `StringComparison.Ordinal`) and omits lowercase `"role"`, whereas .NET's `ClaimsPrincipal.FindAll` and `IsInRole` compare claim types case-insensitively (`StringComparison.OrdinalIgnoreCase`). Differently cased custom claim keys such as `"SUB"`, `"ISS"`, `"IDB:security-version"`, or differently cased `ClaimTypes.Role` pass validation and collide with reserved claims during identity, session-version, or role checks.
  - **Suggested fix**: Compare all reserved claim names (including `"role"`) and the `"idb:"` prefix using `StringComparison.OrdinalIgnoreCase`.
  - **Verification**: Add unit tests verifying that `CreateManagedAccountAsync` and `AuthenticateAsync` reject mixed-case variants of `"sub"`, `"iss"`, `"role"`, `ClaimTypes.Role`, and `"idb:*"`.

- [x] **SEC-03 (Medium — Memory Amplification DoS): Enforce pre-deserialization bounds in `ProtobufObjectSerializer`**
  - **Files**: `src/InterfaceDB.Serialization.Protobuf/ProtobufObjectSerializer.cs` (`ReadMessage`, `Validate`), `src/InterfaceDB.Serialization.Protobuf/EnvelopeMessage.cs`.
  - **Problem**: `ReadMessage` runs `EnvelopeModel.Deserialize(typeof(EnvelopeMessage), data)` before `Validate(message)`. Because `EnvelopeMessage.EncryptedFields` is an unbounded `List<EncryptedFieldMessage>`, a 4 MiB payload with repeated 2-byte empty field-8 tags (`0x42 0x00`) allocates ~2 million `EncryptedFieldMessage` instances (~150+ MB heap amplification) before `Validate()` rejects the first empty `Name`. `Validate()` also does not enforce `Ciphertext.Length > 0` or bound metadata string lengths.
  - **Suggested fix**: Decode `EnvelopeMessage` with a streaming `ProtoReader.State` loop enforcing `MaximumEncryptedFields`, per-field string length limits, `FormatVersion == 1`, and non-empty `Ciphertext` before allocating collection entries.
  - **Verification**: Add an adversarial deserialization test with many repeated field-8 entries verifying bounded allocation and fail-closed `InvalidDataException`.

- [x] **SEC-04 (Medium — Identity Validation Parity): Enforce single bounded `iss` and `sub` claims in `TcpPeerRelayHost`**
  - **Files**: `src/InterfaceDB.Transport.Repositories/Peers/TcpPeerRelayHost.cs` (`RunAsync`).
  - **Problem**: `TcpPeerRelayHost` reads `identity.Principal.FindFirst("iss")?.Value` and `FindFirst("sub")?.Value` instead of enforcing exactly one non-empty, bounded `"iss"` and `"sub"` claim as `DataAccessClaims.TrySubject` and `AuthenticatedIdentityExtensions.GetAccountIdentity` do. With a custom `IAccessTokenValidator`, duplicate `"iss"`/`"sub"` claims are silently accepted (first-wins).
  - **Suggested fix**: Replace the `FindFirst` lookups with `DataAccessClaims.TrySubject(identity, out var issuer, out var subject)` (or `identity.GetAccountIdentity()`) and reject invalid identities with `PeerProtocolException(PeerError.Unauthorized)`.
  - **Verification**: Add a `TcpPeerRelayHost` test verifying that tokens/principals with duplicate or missing `iss`/`sub` claims are rejected as `Unauthorized`.

- [x] **SEC-05 (Low-Medium — Defense-in-Depth): Harden field deserialization and proxy type validation**
  - **Files**: `Idb.Libraries/Implementation/Encryption/EncryptedStorageDispatchProxy.cs` (`Invoke`), `src/InterfaceDB.ConflictResolution/ThreeWayMergeStrategy.cs` (`ValidateRuntime`).
  - **Suggested fixes**:
    1. In `EncryptedStorageDispatchProxy.Invoke`, deserialize decrypted field payloads with `MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData)` (matching `EncryptedMigrationFields` and `BinaryObjectSerializer`).
    2. In `ThreeWayMergeStrategy.ValidateRuntime`, resolve dynamic proxy types via `value is IWrappedContractInstance<T> wrapped ? wrapped.Implementation.GetType() : value.GetType()` instead of `Type.GetType(value.Envelope.ImplementationTypeName)` and remove the unbounded `_encodedTypes` cache.

- [x] **SEC-06 (Low — Resource Bounds): Bound `SegmentCore` read handles and recycle Atlas WAL after concurrent compaction**
  - **Files**: `InterfaceDB.Storage.SegmentCore/SegmentCore/ObjectLogRecordReader.cs`, `src/InterfaceDB.Storage.Atlas/AtlasConcurrentCompaction.cs`.
  - **Suggested fixes**:
    1. Replace the unbounded `_asynchronousHandles` and `_synchronousHandles` dictionaries in `ObjectLogRecordReader` (which retain up to 2 OS file descriptors per rolled segment until compaction/dispose and risk `EMFILE` on Linux/macOS/Android) with a bounded LRU handle cache (matching Atlas's `SegmentReadHandleCache` lease model).
    2. After `CompactConcurrentCoreAsync` publishes a new group set and drains old readers, call `_transactionLog.RecycleAsync(snapshot.TransactionWatermark, ...)` (when safe) so `commits.idbatx` and `_transactionLog._commits` do not grow unboundedly under concurrent-only compaction workloads.

### Correctness edge cases

- [x] **BUG-18A: Guarded null captured member chains in `SearchIndexStore.TryEvaluateMember`**
  - **Files**: `Idb.Libraries/Implementation/Indexes/SearchIndexStore.cs` (`TryEvaluateMember`).
  - **Problem**: When `member.Expression` evaluates to `null` (for example `x => holder.Child == null || x.Code == holder.Child.Target`), `property.GetValue(null)` throws an unhandled `TargetException` during `SearchAsync` and `ExplainSearch`.
  - **Suggested fix**: Return `false` when `member.Expression is not null && instance is null` so planning falls back to evaluating the compiled predicate—preserving `NullReferenceException` for unguarded predicates while allowing guarded predicates to match `QueryManyAsync`.

- [x] **BUG-18B: Concrete-type queries on `ResilientRepository` with `[EncryptedStorageField]` proxies**
  - **Files**: `src/InterfaceDB.Repositories/ResilientRepository.Composition.cs` (`ReadCompositionAsync`).
  - **Problem**: `Select(...)` uses `.OfType<TItem>()`, which returns `0` results for `EncryptedStorageDispatchProxy<TContract>` instances when `TItem` is a concrete implementation type.
  - **Suggested fix**: Materialize concrete matches through `ContractInstance<TContract>.TryRead<TItem>` (consistent with `SearchIndexManager` and `Repository`), preserving detached copy isolation.

- [x] **BUG-18C: Max-size batch + server-appended revision clock returns `OutcomeUnknown`**
  - **Files**: `InterfaceDB.Transport/RepositoryRevisionStore.cs` (`ExecuteAsync`), `InterfaceDB.Transport/SegmentCoreEncodedEnvelopeStore.cs` (`SnapshotRequest`).
  - **Problem**: When a session holds `_reservedFloor` and executes an `ApplyBatch` of `limits.MaximumBatchItems` mutations (or a `Put` right at the frame byte ceiling), appending `ClockKey` exceeds the inner store's batch/frame limit and throws `ArgumentException`. `TcpStoreHost` classifies non-`EncodedStoreRequestRejectedException` failures on mutations as `RemoteErrorCode.OutcomeUnknown` and drops the session even though storage was not mutated.
  - **Suggested fix**: Pre-check the `+1` clock slot (and frame budget) inside `RepositoryRevisionStore.ExecuteAsync` before invoking `inner.ApplyBatchAsync` and throw `EncodedStoreRequestRejectedException(RemoteErrorCode.LimitExceeded, ...)`.

### Performance optimization backlog

- [x] **PERF-18A (High): Avoid full-dataset scans on point reads and writes in `ResilientRepository.Composition`**
  - **Files**: `src/InterfaceDB.Repositories/ResilientRepository.Composition.cs` (`ReadCompositionAsync`, `WriteCompositionAsync`, `CompositionSnapshotAsync`).
  - **Problem**: Every `ReadCompositionAsync` and `WriteCompositionAsync` scans and deserializes the entire local repository via `CompositionSnapshotAsync`, copies every non-tombstone record before applying `filter`, and in `RemoteFirst` mode performs a full remote TCP enumeration (`CompositionSnapshotAsync(_peer, ...)`) on every single `SaveAsync` or `DeleteAsync`.
  - **Suggested fix**: Use key-targeted reads (`GetPhysicalAsync` / `QueryByStorageKeyAsync`) and a lightweight tracked record-count and pending-key set for point operations, and defer `CreateApplicationCopy` until after `filter` matches where local reads are already isolated committed copies.

- [x] **PERF-18B (High): Zero-copy `ReadRevision` and pooled serialization in `ProtobufObjectSerializer`**
  - **Files**: `src/InterfaceDB.Serialization.Protobuf/ProtobufObjectSerializer.cs` (`Serialize`, `ReadRevision`, `ReadRevisionAsync`).
  - **Problem**: `ReadRevision` deserializes the full `EnvelopeMessage` (including copying `Payload` and all `EncryptedFields`) just to read field 4 (`Revision`), and `ReadRevisionAsync` buffers the entire stream up to 4 MiB first. `Serialize` allocates two growing `BoundedBuffer` (`MemoryStream`) instances, calls `.ToArray()` twice, and runs LINQ `OrderBy` even when `EncryptedFields.Count == 0`.
  - **Suggested fix**: Implement a streaming `ProtoReader.State` tag scan for `ReadRevision` (skipping `Payload` bytes without allocation), use `PooledByteBufferWriter` in `Serialize`, and skip `OrderBy` when `EncryptedFields.Count <= 1`.

- [x] **PERF-18C (High): Eliminate exception-driven expression compilation in `SearchIndexStore.TryEvaluate`**
  - **Files**: `Idb.Libraries/Implementation/Indexes/SearchIndexStore.cs` (`TryEvaluate`).
  - **Problem**: Expressions referencing the lambda parameter (such as `x.Code == x.SecondaryCode`) fail `Expression.Lambda(...).Compile()` with `InvalidOperationException` on every call because `ConditionalWeakTable.GetValue` does not cache throwing factories.
  - **Suggested fix**: Run a fast `ContainsParameterExpression` check before compiling and cache non-constant expressions so planning never uses exceptions for control flow.

- [x] **PERF-18D (Medium-High): Reduce redundant field-crypto roundtrips and per-call `AesGcm` overhead**
  - **Files**: `Idb.Libraries/Implementation/Encryption/AesGcmEncryptor.cs`, `Idb.Libraries/Implementation/Indexes/EnvelopeLifecycle.cs`, `Idb.Libraries/Implementation/Encryption/EncryptedStorageFieldProcessor.cs`.
  - **Suggested fixes**:
    1. In `AesGcmEncryptor`, replace `RandomNumberGenerator.GetBytes(_options.NonceSize)` with `stackalloc` + `RandomNumberGenerator.Fill`, cache UTF-8 `keyId` bytes, and reuse/pool `AesGcm` instances per active key (disposing on rotation) instead of creating a new native CNG/OpenSSL handle on every record or field access.
    2. For `Multiple`-cardinality inserts with `[EncryptedStorageField]`, defer initial field encryption until the final suffixed physical key is assigned (avoiding encrypt -> decrypt -> re-encrypt in `WrapAsync` + `BindFields`), and carry forward unchanged proxy ciphertexts when context and key have not changed.

- [x] **PERF-18E (Medium): Eliminate double payload copies and multi-record TLS writes in transport codecs**
  - **Files**: `InterfaceDB.Transport/TransportFrameCodec.cs`, `InterfaceDB.Transport/TcpStoreHost.cs`, `InterfaceDB.Transport/SegmentCoreEncodedEnvelopeStore.cs`, `src/InterfaceDB.Transport.Repositories/Peers/PeerFrameCodec.cs`.
  - **Suggested fixes**:
    1. In `TransportFrameCodec`, rent a pooled buffer with a 44-byte reserved header prefix and write directly to the stream instead of resizing from 256 bytes and copying the full body into a second `byte[]`.
    2. Avoid double `.ToArray()` cloning of request payloads between `TcpStoreHost` (`validatingWrite`) and `SegmentCoreEncodedEnvelopeStore.SnapshotRequest` when the frame codec already produced freshly owned arrays.
    3. In `PeerFrameCodec.WriteAsync`, coalesce `prefix + header` (and small payloads) into one pooled buffer instead of issuing 3 separate `SslStream.WriteAsync` calls on a `NoDelay = true` socket.

- [x] **PERF-18F (Medium): Atlas concurrent compaction diffing, `CountAsync`, and `ThreeWayMergeStrategy` dictionary comparison**
  - **Files**: `src/InterfaceDB.Storage.Atlas/AtlasConcurrentCompaction.cs`, `src/InterfaceDB.Storage.Atlas/AtlasCoreStore.cs`, `src/InterfaceDB.ConflictResolution/ThreeWayMergeStrategy.cs`.
  - **Suggested fixes**:
    1. In `AtlasConcurrentCompaction.CompactConcurrentCoreAsync`, compare `(Source, TargetGroup)` instead of `old != r` (which includes global `PlacementGeneration`) so an unrelated prefix registration during pass 1 does not force pass 2 to re-copy all untouched records.
    2. Avoid full `ResolveLiveRecordsAsync()` materialization inside `AtlasCoreStore.CountAsync()` when group live counts can be resolved directly without allocating every record tuple.
    3. In `ThreeWayMergeStrategy.StructuralEqual`, replace the `O(N^2)` nested `IDictionary` loop (which hits the default `MaximumCollectionItems = 16_384` work limit at ~180 entries) with `O(N)` key lookup/hashing while preserving declared scalar key equality.

## Preview.11: direct TCP access

Preview.11 included an online TCP connector, JWT authentication, a runnable host and
disposable pub/sub subscriptions. Client requests use one remote database; local database
composition and offline synchronization are outside this connector. MessagePack remains open
source. See [integration](tcp-repository.md) and [release notes](preview11-release-notes.md).

## Proposed: TCP connection reuse and optional pooling

**Updated 22 December 2026.** The [typed repository](tcp-repository.md#reusing-a-connection)
can reuse one idle TLS connection per instance. Connection pooling across repositories remains
deferred. Each operation authenticates and releases its own lease before the client
can reuse the connection. [Committed read views](tcp-transport.md#committed-read-views)
let independent clients read a published generation while another session writes.

One Windows loopback run over 10,000 SegmentCore objects used 4 physical connections for 366
authenticated admissions, including discovery and a second client. Each mixed-version control
used 366 connections. The median of 200 warm record-ID reads was 0.82 ms with both ends
updated, versus 2.49 and 2.70 ms with one end updated. JWT validation remained active.
Batch inserts and full-snapshot exact searches took slightly longer than both controls.
These are observations from a development build. WAN latency, tunnel capacity and concurrent
throughput still need measurement before drawing deployment conclusions.

| Alternative | Intended benefit and constraint |
| --- | --- |
| Connection per operation | Available with reuse disabled or no spare idle capacity. |
| One connection owned by a repository | Implemented. Both peers must negotiate reuse. Account, scope and authorization checks run on every lease. |
| Optional bounded pool of authenticated connections | Borrows an idle compatible connection for an operation and returns a healthy connection afterward. Consider only when multiple independent callers benefit beyond the single-connection option. |

The current repository serializes its operations. A larger pool alone does not add repository
concurrency or remove contention between clients sharing one data scope. Storage-provider handle
pooling is a separate provider concern; page-based storage is neither a prerequisite nor a reason
to enable TCP pooling. Keep connection management independent of storage engines and serializers,
using focused abstractions, composition and DI for acquisition, ownership and reuse policy.

### Design and correctness requirements

1. Separate authenticated connection lifetime from storage-operation lease lifetime before
   reusing connections. An idle connection must hold no exclusive data-scope lease. Preserve the
   complete snapshot/operation boundary; release ownership only after admitted work has settled,
   including cancellation, timeout and disconnect. Do not release a lease while a commit is running.
2. Bind reuse to the endpoint, TLS trust/credential identity, authenticated account, store alias,
   server-approved data scope and negotiated protocol/serializer compatibility. Do not lend a
   session across accounts or scopes, or place raw credentials in pool keys or diagnostics.
3. Continue authorization checks for every operation. Enforce authentication expiry, account
   switching, scope changes and server policy/version changes. Retire or securely reauthenticate
   sessions as appropriate; pooling must not extend an authorization grant or enable offline access.
4. Allow only one borrower and one active request sequence per connection unless a separately
   designed multiplexing protocol is introduced. Return only clean, fully consumed sessions;
   discard connections with pending replies, transport faults or uncertain mutation outcomes.
   Preserve durable acknowledgements and reconciliation; never automatically replay an uncertain write.
5. Bound total/idle connections, acquisition waits and idle/absolute lifetimes. Support cancellation,
   disposal and host shutdown, and reserve capacity for ordinary operations alongside subscriptions.
   Evaluate any intermediary tunnel limits too. Configure budgets from measured workloads rather
   than removing admission safeguards or keeping unlimited idle sockets.
6. Keep pub/sub connections under their explicit subscription ownership, separate from borrowed
   operation connections. Preserve client-owned reconnect/resubscribe, change cursors and catch-up;
   healthy sources must not start polling for data. Pooling does not fix idle-tunnel or token-renewal bugs.
7. Negotiate optional lease features within the current TCP protocol. Test that both
   endpoints reject unsupported protocol versions before granting a lease.

### Remaining qualification and criteria for a larger pool

Separate connection/TLS/authentication setup, admission wait, snapshot hydration and actual
storage work. Compare any candidate with the current options using identical
payloads, authorization, serializers, cache settings, durability and result validation. Include
sequential operations, concurrent clients in the same and different scopes, persistent subscribers,
direct TCP and a representative tunneled/latency-limited path. Measure both cold and warm behavior.

Record p50/p95/p99 end-to-end latency, throughput, handshake/authentication counts, CPU, allocations,
open/idle sockets, queue waits and rejections. Report regressions as well as gains, especially at
low concurrency. Do not attribute changes in snapshot/query implementation to connection reuse.

Require regression coverage for cross-account isolation, same-scope competing clients, policy and
token changes, subscription delivery across reconnect, stale/broken pooled connections, cancellation,
shutdown/drain, revision conflicts and lost acknowledgements. Compare committed values and reopen
results, not merely operation counts. Set workload-specific acceptance targets before comparing runs.

Choose the simplest option that meets those targets without weakening existing guarantees. If a
single persistent connection is sufficient, do not add a pool. If no repeatable improvement justifies
either option, retain the current lifecycle. Document the tested workload, resource trade-offs and
compatibility requirements before enabling a new default; this proposal is not a release gate.

## Studio and embedded analytics

**Source preview and proposals · updated 1 January 2027.** Can an application use its stored interfaces for both
day-to-day work and statistical reporting, without a second database service? Start with
embedded analytics. Revisit large-scale historical ingestion, distributed processing and
general data warehousing only when a measured workload calls for them.

**Available today.** The [Studio source preview](studio.md) uses MAUI Blazor Hybrid.
It has read-only Design and Data views, embeddable Razor components, a color scheme
picker and the iDB Cube icon. The host chooses which interfaces and fields to expose.
The [interface card](studio.md#add-a-cache-or-a-group) now offers opt-in record caching
and a reporting group. `IGroup` calculates one dimension at a time over an authorized
source. `ICache<T>` can hold projected pages or just the group results with independent
limits. The Studio TCP endpoint accepts approved grouped reads on the host. File,
SegmentCore and Atlas can stream committed objects without warming the ordinary
object cache. [Configuration and measurements](cache-and-groups.md) cover the local
one-million-record check and the effect of a delayed acknowledgement on a second save.

**Memory repository · 17 December 2026.** The [source implementation](memory-repository.md)
supports a complete process-local dataset, ordered write-through or bounded write-behind to
local providers, and ordinary repository notifications. The Studio sample uses it for
`ICartItem`. The write-behind queue is volatile. Evaluate sustained mixed loads, larger
working sets and recovery requirements before extending delivery to remote targets.

**Regional cache work remains open.** Keep working records and derived totals in
different budgets. Place a partial application cache on the record path only. Require
a complete authorized snapshot for every report. Count replicas once. Use disposable
subscriptions, durable progress and recovery after missed changes. Measure a design
that releases unrelated local saves during network waits. Keep durable pending edits,
identity validation, revision checks, ordering and reconciliation of uncertain outcomes.
Prove this with disconnections, conflicts, retries and restarts before changing the write path.

[Linked local reads](relationships.md) match two independent stores at a time using
declared keys, filters and a query planner. Each read validates and buffers its own
results. Two successive joins do not give a single snapshot across three stores.

### Live analytics proposal

[InterfaceDB.Analytics](analytics.md) supports local reports on one indexed repository.
Register a named report for a dashboard or calculate a one-time answer. Local reads
include committed changes and exclude rollbacks. The package allows applications
to choose an executor per named report.

**Proposed next step.** A separate analytics service could receive committed changes
as they arrive. An application could keep its order count local and send its monthly
sales report to that service. Let the caller see the last verified remote totals with
their age or wait for changes committed when the query began. Apply the same
freshness rules to one-time questions. No scheduled job should be necessary.

#### What if an order disappears?

Keep enough information to remove the previous contribution even when the
object itself is gone. If an order changes from R100 to R150, add R50. If it moves
from one country to another, move R150 between the two groups. A confirmed
deletion then subtracts R150 and one order exactly once. Replaying the event
or repairing a stale index must never subtract the same sale twice.

Follow the [existing null rules](cache-and-groups.md#when-a-value-is-missing).
An expired weak reference or a delayed event cannot prove deletion. If the
reporting server misses changes, recover them or rebuild from a verified
source. Until then, return an older verified answer only if the caller still
has permission and accepts its age. Otherwise report that the answer is
unavailable. Never treat access denial as zero sales.

### Later work across repositories

Extend the Stationery shop report across stores.
Use `IOrder.Total` as the measure and `IProduct.Category` and `IDelivery.Method` as the
dimensions. Group delivered orders by category and delivery method without requiring
SQL. Count each order once in the grand total. If one order uses two methods, define
how to divide its value before adding the method subtotals together.

### Checks for the first report

An isolated experiment used SegmentCore orders, an Atlas product catalogue and File
deliveries. It combined two existing relationship queries in application code over
fictional data. Turn these observations into regression tests before optimizing.

| Scenario | Expected result |
| --- | --- |
| Original catalogue | All 45 orders total R10,807.20. The 11 delivered orders total R2,775.90. |
| Add a second shipment to order 10423 | Count 12 shipments and 11 delivered orders. Summing joined pairs gives R3,255.60 and overstates order value by R479.70. The order total must stay R2,775.90. |
| Move product 301 from Stationery to Gifts | A current-category report moves nine orders worth R2,241.00. A purchase-time report must retain the original category when recorded. Mark missing history as unknown. |
| Remove product 301 | The inner join returns 36 orders. A report covering all orders must retain all 45 and account for the nine missing matches. |

This checks reporting semantics on a small sample. Scale, concurrent updates, recovery
and cross-account access still need independent tests.

### Proposed delivery sequence

1. **Extend the model to linked data.** Build on the optional analytics package,
   its indexed fields and named stores. Require a stable identity for the item being counted, the
   expected number of matches per link and an approved path through the repositories.
   Reject ambiguous paths and invalid matches. Keep storage, serializers and query
   execution behind focused interfaces.
2. **Compute linked summaries on demand.** Reuse compatible indexes and explain the plan.
   Bound work and validate a consistent view across all inputs before returning totals.
   Keep the current viewer usable without registering analytics. A later read-only
   Analytics tab could offer charts and authorized drill-down.
3. **Maintain frequently used totals.** Compare on-demand results with persistent
   summaries in separate SegmentCore or Atlas repositories. On a committed insert add
   its contribution, on an edit replace the old contribution, and on deletion remove it.
   Retain enough state to handle changes to related records. Keep sum and count for
   averages. Recompute affected groups when an edit removes their minimum or maximum.
   Publish refreshed results through disposable subscriptions without polling or
   feeding summary writes back into the source.
4. **Recover and preserve history.** [Local notifications](repository-notifications.md)
   can signal changes but cannot replay a missed interval. Persist progress with the
   applied changes, tolerate duplicates and rebuild from a validated snapshot after a
   gap. Show when a result was last verified. Preserve time-stamped facts or dimension
   versions for historical reports, with explicit retention and migration rules. A
   rebuild from current records alone cannot reconstruct lost history.
5. **Extend reporting.** Evaluate monthly and year-over-year comparisons, advanced
   statistics, live dashboards and analytical exports. Specify
   time zones, currency handling and how corrections affect past periods. Extend
   authorized host grouping to validated linked sources without copying every
   record to the client. Limit execution to hosts permitted and able to
   read the inputs. Keep reconnection and resubscription with the client. Existing
   linked reads remain local.

### Conditions for adoption

- **Access and encryption apply from the first report.** Authorize every participating
  store and field before aggregation. Bind summaries, caches, checkpoints and subscriptions
  to the approved [account, membership, tenant or shared dataset](repository-access.md).
  Allow shared reference data only through an explicit grant. A Studio role or a link
  grants no cross-tenant access. Recheck permissions on cached reads, drill-down,
  notifications and export. Test revocation, account switches and disclosure through
  small groups. Keep protected fields excluded by default and preserve
  [scoped encryption and key migration](scoped-encryption.md) for derived data.
- **Protect ordinary workloads.** With analytics disabled, require no extra indexes,
  subscriptions or write maintenance. Preserve durability, revision checks, transactions
  and existing event behavior. Compare the unchanged build, analytics disabled, live
  queries and maintained summaries on identical inputs. Record query latency, write
  throughput, memory, storage, refresh lag and restart time at 10k, 100k and 1M records.
  Compare totals against a full recomputation after edits, deletes, concurrent writes,
  interrupted updates and reconnects. Record regressions alongside gains.
- **Decide packaging before distribution.** Review the [applicable terms](licensing.md)
  and keep [sponsorship voluntary](../SPONSORING.md). Evaluate a free Studio and
  basic analytics alongside optional advanced tooling and support. Validate demand
  before building licensing infrastructure. All editions must enforce the same
  security requirements. No analytics edition, price or release date is committed.

## Current Baseline

The file-backed provider currently includes:

- interface-first repositories and polymorphic implementation recovery;
- single/multiple cardinality and custom identity factories;
- metadata, weak, and strong cache modes;
- exact, range, ordinal prefix/suffix, and ordinal contains indexes;
- cost-aware query planning and plan explanations;
- cross-process write/delete coordination and restart recovery;
- file watcher reconciliation and in-process notifications;
- eager/lazy migrations and contract baseline analysis;
- AES-GCM envelope/field encryption and key rotation;
- fair SQLite/Dapper materialization, stress, and crash-recovery gates.

## Priority 0: Public Release Readiness

The published MIT previews retain their original terms. See [licensing](licensing.md)
for the current distribution and the separate MIT components.

Completed release foundations include package identity, semantic-versioning and storage/
envelope/API compatibility policies, Windows and Linux correctness gates, mixed/forced-termination/
disk-capacity qualification, backup/restore and integrity tooling, clean-package consumption, and
old-package-to-current-source upgrade validation. The repository also contains Windows and Linux CI,
Dependabot configuration, contribution guidance, security reporting guidance, and a complete
documentation index.

The [preview.20 release checks](preview20-validation.md) include a fresh install from
NuGet.org. Earlier [TCP and JWT release notes](preview11-release-notes.md) cover the
first public TCP connector and the upgrade from preview.10.

Virtualized Linux correctness remains mandatory. A 15% throughput lead over SQLite is
an advisory performance target. The following checks support the stable durability claim.

1. Run the documented 10k/100k production gate on at least one additional Windows machine.
2. Add macOS build/storage coverage; Windows Credential Manager tests remain Windows-only.
3. Execute and retain an actual acknowledged-write physical power cut before stable `10.0.0`.

## Priority 1: SegmentCore Storage Provider

The source-backed design, failure invariants, phased implementation, and admission gates are specified in [Object-Native Storage Engine Research And Plan](object-native-storage-engine-plan.md).

Phase 0 is complete and produced a **no-go** for a custom isolated explicit-`FlushToDisk` engine. The measured checksummed append log was only 2.9% faster than SQLite direct `FULL` at p50 on Windows and 1.5% faster in the virtualized Linux run, below the required 15%; Linux p95 was also slower. See [Object-Native Storage Phase 0 Results](object-log-phase-zero-results.md).

The approved NVMe follow-up produced a **conditional go** for a minimal production-engine phase. Native Windows write-through stripes reached roughly 34,000 durable saves/s for 512-byte objects; virtualized Linux instead favored one explicit-flush group-commit log at roughly 3,600 saves/s under concurrency 32. Deterministic tests and representative forced-process-termination cycles passed. See [Object-Native Storage NVMe Prototype Results](object-log-nvme-prototype-results.md).

The checkpointed primary-index/direct-read follow-up is now named **SegmentCore** and produced a **go for an isolated production-provider implementation**. It retained concurrent append performance while adding materialized exact reads, updates, tombstones, checkpoints, checkpoint-tail recovery, and mixed workloads. The hardened 100,000-object run reached roughly 34,000 durable saves/s, 359,000 post-reopen materialized reads/s, and 147,000 mixed operations/s. Streaming reduced checkpoint allocation from 23.1 MB to about 102 KB and reopen allocation from 32.9 MB to 22.4 MB. See [SegmentCore Prototype Results](segment-core-prototype-results.md).

Store-local atomic multi-object transaction scoping is implemented with two immutable per-store protocols. Participant commit remains the correctness/control path. The mutation-bearing WAL prepares derived frames, uses concurrent group commit to durably acknowledge complete payloads and original locators, rebuilds missing frames during recovery, and leaves implicit one-object autocommit unchanged. Checkpoint-aware recycling rebases through the oldest retained recovery root and now uses reclaim/maximum-size thresholds to avoid replacing a small WAL after every checkpoint. The final explicit-flush run was 1.01x, 1.00x, 1.05x, and 1.21x faster than SQLite at batches 1, 10, 100, and 1,000 before maintenance. See [SegmentCore Transactions And Performance](segment-core-transactions.md).

The native-Windows write-through profile benefits from contiguous batched frame writes: mutation WAL was 8.67x, 5.48x, 4.13x, and 2.22x faster than SQLite before maintenance at batches 1, 10, 100, and 1,000. Independent autocommit was 14.54x faster. Named `Portable`, `LowMemory`, `HighThroughput`, `WindowsNvme`, and `Custom` hardware profiles resolve through `StoragePolicy` into complete SegmentCore options. Durability strategy remains immutable per store; a safe adaptive dual-path design remains research work.

The current file-per-object Durable path measured 5.574 ms median in the 2026-09-02 local quick gate, down from 15.299 ms without weakening tested recovery behavior. The remaining difference from SQLite is dominated by creating, locking, and publishing an independently recoverable object file. File discovery no longer schedules one thread-pool hop per object, and valid default file identities now avoid a redundant sanitized-key allocation.

The provider implementation is now packaged as `InterfaceDB.Storage.SegmentCore` and integrated behind `IEnvelopeRepository<TContract>`. It preserves the public repository/query layer, MessagePack envelopes, polymorphism, encryption hooks, notifications, and the existing exact/range/RadixForge prefix/suffix/contains index manager. Checksummed secondary-index catalogs now avoid payload hydration on a valid warm reopen and safely rebuild when stale, corrupt, or schema-incompatible. It remains opt-in and does not replace the file provider.

1. Append checksummed mutation records to a reused journal handle.
2. Select a qualified durability policy: parallel write-through stripes on supported Windows storage, grouped explicit flush where that wins, and a conservative fallback elsewhere.
3. Load the checkpointed primary locator catalog and replay only committed tail records.
4. Ignore or truncate incomplete tails.
5. Use bounded queues, explicit wait/reject overload policy, full/delta checkpoints, bounded retention, dirty-stripe flush accounting, background checkpoint publication, integrity verification, free-space admission, and bounded copy-forward compaction.
6. Preserve object-at-a-time acknowledgement; do not depend on an unfair multi-object transaction comparison.
7. Benchmark disk-to-materialized-object behavior against the file provider and SQLite.

This provider complements rather than replaces the per-object file provider. The current provider remains valuable when independent, inspectable files are the requirement.

### Completed SegmentCore Production-Candidate Work

The production pass completed:

1. A production-named, packable .NET 10 provider project and public `Idb.Storage.SegmentCore` API.
2. Full `IRepository<TContract>`/DI integration with atomic bulk saves, polymorphism, encryption hooks, cache policy, notifications, and the existing query planner/index manager.
3. Dirty-stripe flush accounting, no redundant write-through checkpoint flushes, checkpoint capture under a short barrier, and durable publication while new writes continue.
4. Parallel stripe reopen and validated checkpoint-tail recovery.
5. Automatic checkpoint/compaction maintenance with surfaced errors and mutation watermarks.
6. Interruption-safe copy-forward compaction with bounded record copies, bounded per-stripe preparation, two independently published recovery roots, free-space admission, and detailed pause telemetry. In the final two-update run it reclaimed 1,292.5 KiB; the longest observed exclusive slices were 15.6 ms under explicit flush and 9.9 ms under write-through.
7. Public integrity verification and store/provider health statistics.
8. End-to-end provider tests for bulk write, indexed query, delete, checkpoint, integrity, reopen, bounded compaction, hardware-profile resolution, precedence, validation, and every named profile's write/checkpoint/reopen path. The maintained suite includes lifetime-owner, symlink-alias, concurrent-initialization, and shutdown-admission regressions on both Windows and Linux.
9. Provider-neutral hardware profiles, explicit provider-option precedence, observable effective options, and public physical read/write coalescing controls.
10. True concurrent WAL group commit, allocation-reusing striped batch queues, no-op checkpoint generation reuse, lazy delta composition, and reclaim/maximum-size WAL recycle thresholds.
11. Checksummed, schema-bound, primary-locator-bound secondary-index catalogs for exact, range, ordinal prefix/suffix, and ordinal contains indexes. Warm indexed startup requires no payload deserialization; stale and corrupt catalogs rebuild from authoritative objects.
12. Bounded streaming enumeration/integrity verification, allocation-light small raw-payload point reads, passing write-through storage-core gates at 100,000 and 1,000,000 records, and a two-boot physical power-loss writer/validator harness.
13. A checksummed retained-WAL seek boundary that reduced the prior 51-53 ms small-transaction reopen cases to 9.77-14.60 ms without making the sidecar recovery authority.
14. Resident, paged, and automatic primary-locator modes. At one million raw records the latest paged mode reopened the raw store in 42.6 ms versus 927.2 ms resident and reduced reopen allocation by 82.0%, with documented checkpoint and raw-payload random-read trade-offs.
15. Provider-native, explicit, source-preserving, resumable contract migration with strict/tolerant modes, target checkpointing, and integrity verification.
16. Point-consistent online backup and non-overwriting restore with immutable-prefix capture, SHA-256 inventory, staged reopen/integrity validation, and atomic directory publication.
17. A checksummed storage format and router manifest, explicit serialization identity and a test-enforced exported API baseline. For current formats see [deployment requirements](current-runtime.md).
18. Automated long mixed-load and ENOSPC-equivalent durability-failure qualification plus passing .NET 10 Linux container execution.
19. A genuine raw-payload data-larger-than-memory execution with 35.65 GB live payload against a 34.26 GB managed-memory budget, periodic WAL recycling, full integrity verification, 932.8 ms raw-store reopen with a fully verified 755 MB WAL prefix, and 502.5 one-MiB payload reads/s. It does not instantiate repository objects.
20. Fresh-process complete-`GateRecord` and concurrent multi-process read characterization against SQLite on Windows, plus historical Linux raw-payload characterization. The current Windows harness uses the same codec on both sides, parent-verifies every materialized object/digest, and explicitly confirms the one-owning-process-per-live-store boundary. It remains a storage-core-plus-codec result rather than an `IRepository<T>` secondary-query result.
21. A .NET 10 JIT/CIL audit of measured hot paths. Hardware CRC32C already compiles to direct 64/32/8-bit `crc32` instructions with no calls in the hot loop; slower fused-CRC and custom-radix-sort experiments were reverted rather than shipped.
22. Direct primitive paged-checkpoint arrays, streamed map validation, parallel authoritative/derived validation, parallel map publication, allocation-light key validation, and cached read handles/paths. The final three-run corrected fresh-process object median measured 67,442 complete `GateRecord` objects/s versus SQLite at 38,806/s using the same payload codec and all-field validation. The earlier 64,624-versus-31,182 raw-payload result remains historical storage-core evidence only.
23. A deterministic regression for fresh-segment combined-batch rotation, found by Linux certification, plus a corrected large-payload validator that no longer allocates a failure message for every valid byte.
24. Listener-disabled-by-default `System.Diagnostics.Metrics` telemetry for open stages, maintenance latency/outcomes, and storage sizes, with deterministic instrument tests.
25. Cancellation-safe online backup gate acquisition and staging cleanup, including a regression that cancels while backup waits behind checkpoint publication and then proves the compaction gate remains usable.
26. Local-package upgrade qualification from a retained `1.0.0-preview.2` baseline through current-source mutation, checkpoint, integrity, backup, restore, and reopen.
27. A 10,000-object, five-cycle production pilot through `IRepository<T>` and every persisted index family, plus symmetric pre/post-reclamation measurements against SQLite VACUUM.
28. Startup stage profiling with listener-disabled-by-default headline measurements and opt-in stage diagnostics.
29. Safe overlap of independent checkpoint/WAL/object-log activation, a full-lifetime alias-safe root-owner lease, single-flight repository/index initialization, and shared concurrent disposal. The 100,000-record raw-open regression moved from one 103.5161 ms baseline observation to an 83.0657 ms three-run median while retaining full recovery validation.
30. A fresh-process repository-lifecycle gate that separates raw activation, missing-catalog rebuild, valid-warm catalog installation, first complete object materialization, and same-lifetime repeat initialization. Runtime-type caching and one-shot contains-index compaction reduced a matched 100,000-record warm initialization by 39.78% and allocation by 60.17%; the final five-run warm median was 2,172.41 ms with zero payload deserializations, while repeat initialization was 0.0087 ms p50 with zero allocation.

See [SegmentCore Storage Provider](segment-core-storage-provider.md) for the usable API and final maintained measurements.

### Stable 10 Release Gate

Execute and retain an actual physical power cut. Docker, abrupt process-kill windows, fault
injection, and the graceful two-boot rehearsal pass but are not substitutes for controller-level
evidence. Preview releases can continue. The strongest durability claim and stable
`10.0.0` require this evidence.

### Deferred Product Decisions

1. The first stable release excludes concurrent multi-process live readers. Reconsider a separate read-only snapshot or lease design when a concrete workload requires it. The current same-store probe fails by design while SQLite succeeds.
2. Extend lazy metadata beyond the raw paged primary locator only if repository startup memory remains material: the current InterfaceDB adapter still creates one envelope skeleton per physical key.
3. Keep complete retained-WAL validation. Do not adopt the O(1) checkpoint-boundary shortcut unless a future integrity-policy decision explicitly accepts the weaker recovery guarantee.
4. Consider an explicit detached-upsert API separately. Multiple-cardinality detached instances are inserts by design; tracked-object updates are enforced by the production pilot.
5. Treat the 15% virtualized-Linux lead as an advisory optimization target. Correctness remains mandatory; the maintained full run led SQLite by 5.4% p50 and the latest quick run by 11.1%.
6. Consider a compact catalog format with a runtime-type table and primitive binary values only as an explicitly versioned migration. The present format remains compatible; streaming catalog installation would mainly reduce peak memory and must preserve all-or-nothing footer validation.

### Lower-Priority External Characterization

Bare-metal Linux/NVMe certification and true post-reboot cold-media measurements are useful for
publishing hardware-profile-specific numbers, but they are no longer on the critical path for the
provider API. Run them when another physical machine/controller profile is available. They do not
replace the higher-value physical power-cut evidence, cross-machine Windows gate, or explicit
product-boundary decisions above.

### Future: Hardware Profile Detection Manager

Add an opt-in hardware detection manager that selects and registers a complete `StoragePolicy`
before the storage provider is constructed. The proposed `IStorageHardwareProfileDetector` should
inspect only stable, relevant capabilities such as operating system, processor count, available
memory, filesystem, volume/device type, and known flush/write-through support. It should resolve
those observations to `Portable`, `LowMemory`, `HighThroughput`, or a qualified platform/device
profile and then allow SegmentCore's existing profile resolver to produce the physical options.

Required design rules:

1. Fall back to `Portable` when detection is incomplete or ambiguous.
2. Never silently weaken the requested durability contract.
3. Let an explicitly registered `StoragePolicy` or `SegmentCoreRepositoryOptions` override detection.
4. Expose the detected evidence, selected profile, and effective options through diagnostics.
5. Cache the decision for a store and report hardware/profile drift on later startup.
6. Keep active disk microbenchmarks opt-in; normal startup detection must be bounded and non-destructive.
7. Require qualification evidence before mapping a device to `WindowsNvme` or any future optimized profile.

## Priority 2: Reopen And Query Fixed Costs

- Extend lazy metadata beyond the completed paged raw primary locator; the repository adapter still creates one envelope skeleton per physical key.
- Reduce valid-warm repository startup beyond the completed runtime-type cache and one-shot contains-index compaction. Profiled remaining work is dominated by installing in-memory index structures; do not merely defer it into the first query without an explicit readiness-semantics decision.
- Evaluate a persisted catalog for the file-per-object provider so indexed startup need not deserialize every object, but only after reviewing the interface-layer responsibility with the project owner.
- Retain full retained-WAL prefix verification unless the product explicitly approves the weaker O(1) checkpoint-boundary trust model.
- Extend the current per-expression compiled-delegate cache to normalized, safely reusable query-plan shapes.
- Batch/coalesce candidate hydration for medium and large indexed result sets; small point reads already use an allocation-light random-access path.
- Skip residual evaluation only when semantics are proven fully covered.
- Add distribution/correlation statistics beyond live cardinality.
- Expose a supported custom index-provider contract.

## Priority 3: Search Families

The current source includes literal ordinal contains, tokenized [full text and vector search](storage-text-search.md), multi-index results and an optional ranking interface. Existing `All` declarations keep their original scalar modes.

Further work includes general case-insensitive and culture-aware scalar search, fuzzy matching, alternate nearest-neighbour structures and ranking algorithms. A vector index does not implement literal substring search.

## Priority 4: Security And Operations

### Pre-stable security hardening

Preview.9 introduced the original controls below. Preview.20 extends them with the
December storage and release safeguards.

- [x] New AES-GCM writes use context-bound `IDBE` v3. The authenticated context covers provider,
  repository registration, contract identity, and physical record key.
- [x] Reject unbound ciphertext. Retain named-key rotation of current frames,
  compare-before-replace and full verification.
- [x] Reject unsupported and typeless MessagePack inputs. Current envelope
  runtime types must resolve through a frozen per-contract `StoredRuntimeTypeAllowlist<TContract>`
  before object construction, and MessagePack uses its untrusted-data security settings.
- [x] `StoragePolicy.MaximumStoredObjectBytes` provides pre-allocation file-envelope admission
  with a 256 MiB default.
- [x] Encrypted fields are excluded from inherited type-level indexes. An explicit property index requires consent on the encryption attribute and emits a warning.
- [x] Encrypted repositories purge plaintext catalogs. Eligible SegmentCore and Atlas repositories can save an authenticated, encrypted catalog for explicitly protected indexes.
- [x] Explicit named encryption registration replaces the repository's same-key fallback whether
  it is registered before or after repository registration.
- [x] SegmentCore restore has an explicit `SegmentCoreRestoreOptions` overload and default limits
  for manifest bytes, file count, aggregate bytes, one-file bytes, path depth, duration, free space,
  and remaining reserve. Backup/restore reject observed links, junctions, devices and reparse
  points; restore rejects paths outside the known inventory and does not publish unknown extra files.

**December 14, 2026 source changes**

- [x] Use pinned directory handles, no-follow opens and no-replace publication for Windows and
  Linux SegmentCore and Atlas transfers. Recheck file identity and staged content before publication.
- [x] Exercise both platforms with directory replacement, links, unexpected entries, late mutation,
  capacity rejection and interrupted publication. Linux also ran against a real bounded filesystem.
  Windows used free-space admission and injected failures. The remaining hardware checks are below.
- [x] Add optional local `IRecordRollbackAnchor` verification of stored bytes against an independent
  witness. Protect cache capture, retained edits, writes, deletions and rotation. Enrollment requires
  a trusted baseline. The storage format alone cannot establish freshness.
- [x] Retire the old-data converter and its runtime options. Require supported
  formats for [contract upgrades and provider transfers](current-runtime.md).
- [x] Pin external CI and release actions to full commit IDs, reject floating action references,
  audit transitive dependencies and verify local packages from an empty consumer cache.
  Keep version, source, package, test and OIDC checks.

See [security maintenance](security-maintenance.md) and the [validation record](security-validation-20261214.md).
Before making a deployment-specific claim, qualify the actual target filesystem. Exercise real
Windows volume exhaustion on an isolated test volume, device-specific behavior and the
[power-cut gate](#stable-10-release-gate). The implementation does not establish general safety
on other platforms or prevent restoration of both a database and its independent witness.

Lower-priority security and operations work remains:

- Add cross-platform keychain and external vault providers.
- Decide whether field-encryption profile labels should resolve distinct provider-specific key policies.
- Add application-level traces/log correlation around the completed low-cardinality SegmentCore metrics without leaking secrets.
- Extend [manual recovery procedures](security-maintenance.md#recovery-procedures) with automated repair reports and provider-specific recovery drills.

## Deferred Research

- Git-backed data history should remain an explicit maintenance mode, not a write-path dependency or a substitute for backup.
- Native code should be considered only after a managed trace identifies a stable hot path that justifies interop complexity.
- Remote providers, replication, and distributed transactions would require separate product contracts and are not implied by the local repository API.
