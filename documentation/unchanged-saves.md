# Saving an unchanged object

For supported updates, `StoragePolicy.SkipUnchangedSaves` defaults to `true`.
Use the returned entity to continue editing. An unchanged result keeps its
current revision and produces no new stored row, write notification or index
mutation. An all-unchanged batch makes no data commit. Mixed batches keep
input order and the provider's normal atomicity rules for the changed rows.

```csharp
using InterfaceDB.Engine.Revisions;

var result = await orders.SaveAsync(draft, cancellationToken);
if (EnvelopeWriteOutcome.IsNoChange(result.Envelope))
{
    ShowAlreadyCurrent();
}
```

This outcome describes the completed call. It is transient and is not part of
the persisted envelope. It cannot identify a later competing write. A stale
draft still conflicts under the default revision policy, even when its fields
happen to match the latest committed values.

## Compatibility

Applications using unchanged saves as heartbeats, touches, synchronization
signals or revision increments should set the policy to `false` when
registering the repository, including on TCP clients.

```csharp
var policy = StoragePolicy.Default with { SkipUnchangedSaves = false };
```

* Titan, Orion, SegmentCore and Atlas share the embedded write coordinator.
  The built-in memory and file writers can also compare supported snapshots.
* An opaque TCP client compares the previous encoding verified within the
  current write scope. It still checks the current state and may reserve
  revisions or make reads. Unused reservations can leave gaps. Skipping all
  rows sends no mutation batch or journal entry.
* The built-in MessagePack serializer supports eligible sealed, plain data
  classes. The mapped Protobuf serializer requires a complete, compatible
  `ProtobufSchema`. Both check the implementation layout. Custom serializers
  may implement `IDeferredEnvelopeRevision` when they can produce precisely
  the same bytes after changing only the envelope revision.
* [Local-first and remote-first writes](local-remote-repositories.md) use the
  selected endpoint's comparison. For an ordinary update, MessagePack and
  Protobuf can compare with the original receipt and revision. Only a real
  change replaces that header. A serializer can opt in through
  `IDeferredEnvelopeMetadata` if it preserves the exact normal encoding.
  A queued save reports the same outcome. An unchanged save preserves any
  existing pending delivery, and an already synchronized row stays clean.
* Inserts, deletes, imports, explicit metadata conditions, projected record
  edits, encrypted data, retained edits and custom conflict handlers follow
  their existing policies. A custom policy can itself return a no-change
  decision. Unsupported objects use the ordinary write path.

## What is compared

The writer validates the expected revision under the original write guard.
It serializes the proposed envelope at that revision. Skipping a save
requires an exact match with the entire persisted encoding, including the
physical identity, implementation, schema, extension metadata and object
fields. Replacing a string or array with the
same contents, or changing and then reverting an edit, can therefore be
skipped. Equal business values encoded differently still count as a change.

For a change, the serializer stamps the new revision in the privately owned
proposal before commit. A variable-width revision may require a resized
buffer. The application object is serialized once. A fresh read sees the
new revision only after the provider's normal publication step.

An embedded store can sometimes prove that a proposal changed before
reading the old payload. The built-in cache keeps a two-byte hint derived
from the encoded length and up to 512 leading bytes of a committed record.
The guarded writer checks the cached identity and revision before using the
hint. A difference takes the ordinary write path. A missing or equal hint,
including a collision or an edit later in the body, still requires a verified
comparison of the full stored bytes. The hint stays in memory. It does not
replace integrity checks on reads, conflict resolution or commit confirmation.

Comparison can require a read of the old bytes and always requires encoding
the candidate. An atomic batch with even one changed row
still needs its commit. Measure representative workloads with the policy
both enabled and disabled. See [queue completion](repository-write-queue.md)
for observing individual submissions without blocking on each save.
