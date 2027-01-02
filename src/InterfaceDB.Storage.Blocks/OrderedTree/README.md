<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# OrderedTree storage design

OrderedTree is a separate opt-in InterfaceDB record engine. It shares the experimental
project and typed adapter with Blocks. It has its own factory, session, physical format,
storage directory, file lease, encryption context and DI registration. It does not
open Blocks, Caché or IRIS files. The design uses public descriptions of ordered
storage and an independent implementation. No InterSystems software is required.

See [registration and maintenance](../README.md) and the
[measured comparison](../../../documentation/ordered-tree-and-blocks.md).

## When to try it

Try it when physical keys that are near each other in ordinal order are often read
together, even if inserted at different times. For example, a common prefix and a
fixed-width, zero-padded sequence place related entries together. Raw physical keys
are not an authorization boundary. Enforce access policies at the normal application
or repository boundary.

The ordinary typed API is `IRepository<T>`. Its range and prefix searches use the
existing secondary indexes and fetch complete records. A query on a property such
as `Score` does not become a primary-key range request. The raw session separately
provides an ordered range, with an inclusive lower bound and an exclusive upper
bound. A null bound means unbounded in that direction.

```csharp
IStorageSessionFactory<OrderedTreeStoreOptions, IOrderedTreeStore> factory =
    new OrderedTreeStoreFactory();
await using var store = await factory.OpenAsync(directory, new());
await foreach (var record in store.StreamRangeAsync("orders/000100", "orders/000200", token))
{
    // record.Key is the physical key. record.Payload is an owned byte array.
}
```

The session uses .NET ordinal string order. Numeric interpretation, locale collation
and Unicode normalization would change key identity. They are outside this format.
The raw API expects complete encoded bytes. Use it on a dedicated test store, never
to bypass a typed repository's revisions, protection or index maintenance.

## Tree and file

The immutable directory routes by the inclusive highest key in each subtree.
Internal branches have at most 32 children. The current root and branch metadata
are resident. Decoded leaves use a bounded LRU. The cache charge estimates encoded
storage, keys and entries and is not a hard cap on total process memory. Typed
secondary indexes and envelope metadata still consume memory for each live record.

A leaf holds an ordered run of key/value pairs. The leaf stores the common UTF-8
prefix once, then each suffix and its value or overflow reference. The prefix is
chosen on whole Unicode scalar boundaries. The target applies to the expanded key
sizes, so compression cannot create an unbounded decoded leaf. A single unusually
long key can exceed the target within the configured key ceiling. Values larger
than one quarter of the leaf target live in separate checksummed objects. Updating
a neighboring key reuses the old overflow reference.

For an overflow payload of at most 16 KiB, the reader requests header, contents
and checksum in one window, validates the complete node, then copies the payload
into the caller's array. The temporary pooled buffer is cleared on return. Larger
payloads stream directly into the caller's array, with separate header and checksum
reads. Recovery can reuse its 64 KiB scratch area for any complete node that fits.
These read choices do not change the on-disk format.

Insertions and changes merge in ordinal order. Each affected leaf is rebuilt once
per commit. Inserts inside the existing key space leave room on both sides of a
split. Sequential appends pack the left side and reuse a full leaf when possible.
Empty branches are removed and single-child roots collapse. Partially empty leaves
remain until rewritten or explicitly compacted.

The v1 file uses little-endian integer fields and CRC32 for accidental damage.

| Component | Contents |
| --- | --- |
| 64-byte file header | `IDBTRE01`, version, leaf target, store ID, reserved bytes, checksum |
| 24-byte frame header | Frame magic, total length, increasing physical sequence, reserved bytes, header checksum |
| Immutable objects | Leaf, overflow or branch kind, element count or byte length, body, object checksum |
| Branch reference | Absolute child offset and byte length. Children precede parents. |
| 32-byte commit trailer | Commit magic, root offset and length, live count, sequence, checksum covering the transaction |

Only modified paths and new values are appended. Older roots remain meaningful to
in-progress scans. A complete frame is flushed before its root becomes visible.
A failed submission or barrier latches a fault until explicit reopen. Crash recovery
checks the transaction stream with bounded scratch memory, then validates the
reachable tree, including depth, order, object checksums, counts, address bounds
and overflow contents. It reconstructs the fence keys from the leaves. This still
requires a pass over the history. The root is not a constant-time startup mechanism.

Only a structurally incomplete final frame can be removed during normal recovery.
A malformed complete frame, wrong leaf size or inconsistent current root is rejected.
An offline compaction request rejects a torn source and requires normal recovery
first. Recovery and compaction verify storage bytes without interpreting domain data.

## Trade-offs

Random changes can rewrite a leaf and several internal nodes per changed key.
This cost persists even when compaction later releases the old disk space.
`MaximumCommitBytes` bounds a whole physical frame independently of the logical
batch budget. A definitive admission failure leaves the store writable. For larger
deployments measure sustained update growth, restart cost and worst-case latency.
No online reclamation, crash-safe backup API or provider migration is supplied.
