<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Saving an unchanged object

[Which write should I use?](current-source.md#pick-the-write-operation) · [Run the catalogue](guide/source-catalogue.md) · [Check edits](#checking-an-object-while-editing) · [Undo](#rejecting-an-edit) · [Choose a tracker](#choosing-a-strategy) · [Save a collection](#saving-a-collection)

These examples require the current source. The local tracker and the stored-byte comparison operate at separate points in a save.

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

## Checking an object while editing

`repository.SaveAsync(ernie)` saves one object. Use it to insert a new
record. Keep the object it returns. Objects returned by the built-in
repositories already know which repository and record they belong to.
The C# 14 extensions are available on an interface variable such as
`IPerson ernie`. The tracker lives in the application process. Its state
is never serialized or sent to a server.

```csharp
using InterfaceDB.Contracts;

IPerson ernie = await people.SaveAsync(new Person { Name = "Ernie" }, cancellationToken);
ernie.Name = editedName;
bool pending = ernie.IsChanged;
var result = await ernie.PersistChangesAsync(cancellationToken);
if (result.Exception is { } failure)
{
    ShowSaveError(failure);
    return; // Keep the draft for inspection or recovery.
}
ernie = result.Entity;
if (result.WasStored) ShowSaved();
```

| Result | Meaning |
| --- | --- |
| `WasStored` | The originating repository accepted a write under its configured durability policy. |
| `WasSkipped` | The draft was clean, or the repository confirmed a no-change result. |
| `HasException` | Inspect `Exception` for the original error, including conflicts or a missing repository. The draft remains available. |

A clean `PersistChangesAsync()` checks local state and returns immediately.
It does no serialization, network I/O or revision check. A clean result
can therefore be stale. Use `SaveAsync` when you need a revision check,
an explicit touch or the repository's normal exception behavior. A dirty
draft uses that same save operation. The result gives you the accepted
object, including any changes made by a conflict policy. Keep using
`result.Entity` after a successful call.

Await the operation before editing the same instance again. To inspect an
outcome later, keep `var pending = ernie.PersistChangesAsync().AsTask();`
and then `var result = await pending;`. Requested cancellation propagates as
`OperationCanceledException`. A lost acknowledgement can leave the write
outcome unknown. Read the record again before retrying. A successful local
write under an offline policy can still be waiting for peer delivery.

### Boolean tracking and generated properties

The default strategy uses a Boolean flag for generated scalar setters.
Declare a partial implementation with the InterfaceDB generator enabled.
The generator ships with the core library. A source checkout can reference
`Idb.FilterAnalyzer` as an analyzer with `ReferenceOutputAssembly="false"`.

```csharp
using InterfaceDB.Contracts;

[StorageScope(VersionTag = "1.0.0")]
public interface IPerson : IStoredContract<IPerson>
{
    string Name { get; set; }
    int Age { get; set; }
}

[TrackedObject]
public sealed partial class Person : IPerson
{
    [TrackedProperty] public partial string Name { get; set; } = "";
    [TrackedProperty] public partial int Age { get; set; }
    public IObjectEnvelope<IPerson>? Envelope { get; private set; }
}
```

* The setter marks the draft immediately, including for an assignment of
  the same value or a change followed by a reversion. A supported repository
  can still skip an identical payload. The flag alone holds no original value.
* An in-place change to an array or list bypasses its setter. For supported
  one-dimensional arrays and `List<T>` of scalar values, the built-in
  tracker keeps a snapshot of their contents. Plain auto-properties also
  work without generation through a saved baseline and .NET value comparisons.
  These paths cost memory and comparison time. Only a fully observed scalar
  model gets the flag-only property check.
* Custom setters and overrides keep their code. `IDB010` warns if
  `[TrackedProperty]` is put on an incompatible declaration. Remove the
  attribute to keep your own implementation. When the layout cannot be
  observed safely, such as a proxy, complex nested object or computed
  getter, the tracker reports a possible change and takes the normal
  save path. It never opens those getters to check for changes.
* The Boolean strategy can use a model's own
  [`IChangeTracking`](https://learn.microsoft.com/en-us/dotnet/api/system.componentmodel.ichangetracking).
  That model must report edits to all its saved data. The repository
  accepts the baseline on materialization or a successful save.
  Calling `AcceptChanges()` on a tracker resets its baseline. It does
  not write the record. Application code should use the persistence and
  rejection operations.

### Keeping tracking state on the object

Use the returned instance for later edits. Keep two separately materialized drafts
when you need two independent editing sessions.

#### Where the tracker lives

All three routes use the same configured change strategy and save operations.
These choices affect how the repository finds the tracker for a particular
object. They do not change the wire or stored object format.

1. A generated `[TrackedObject]` class has one private reference per instance,
   even before attachment. The generated route takes priority.
2. An ordinary sealed class can use its existing envelope without an attribute.
   This requires one stored contract, a plain public `Envelope` getter and a
   private automatic setter. The runtime must be able to verify the class,
   including that its own code cannot replace the envelope. This route lasts
   only while the envelope refers to that exact object.
3. Other objects use a weak table keyed by instance. Examples include custom
   getters, proxies, multiple stored contracts, records with copy constructors
   and models with unavailable method bodies. Clearing or replacing a built-in
   envelope preserves the original draft's tracking while the draft is alive.
   Two drafts that share an envelope keep separate trackers.

Use the generated route when you need predictable placement under trimming
or Native AOT. A trimmed model may still qualify for envelope tracking if
its metadata and method bodies remain available. The ordinary shortcut is
disabled when dynamic code is unavailable. Preserve the members needed by
your chosen serializer and tracker.

If your application uses reflection or external code to replace a private
envelope field, set `AppContext.SetSwitch("InterfaceDB.DisableEnvelopeTracking", true)`
at startup, before opening any repositories. This disables the ordinary
shortcut while keeping change detection and generated bindings enabled.

A fully observed generated model with only reporting scalar setters can defer
creating the built-in Boolean or Property tracker until its first use. A setter
reports the change before assignment, so a first edit is visible even if the
application never checked `IsChanged`. Snapshot tracking, custom factories,
native `IChangeTracking` and models with unobserved properties initialize
at attachment. A request to reload can still require a repository read.

#### Choosing the generated route

Put the attribute on a sealed partial class that implements a stored contract.
Use a class without a custom base, explicit layout, finalizer or `ICloneable` implementation.
Enclosing classes must also be partial. Records, proxies and existing models can
continue using ordinary tracking. Warning `IDB012` explains when the generator
leaves a model on the standard path. Without the generator the attribute alone
has no effect. `[TrackedProperty]` independently controls setter generation.

Tracking is local to the object. It adds no serialized property. Custom serializers that inspect private fields must respect
`[NonSerialized]`. Construct a fresh instance for a separate draft. A shallow
copy cannot persist through the original binding and may retain the original
object until the copy is released. Use the object returned by the repository
for subsequent edits.

### Rejecting an edit

```csharp
ernie = await ernie.RejectChangesAsync(cancellationToken);
ernie = await ernie.RejectChangesAsync(reloadFromStore: true, cancellationToken: cancellationToken);
```

Use one of these calls and keep the returned object. The default
`reloadFromStore: false` lets the tracker restore the local baseline if it
has one. The Boolean tracker always reads the original record through its
own repository. On TCP this requires an authorized read. A concurrent update
can therefore become visible. A missing record raises `KeyNotFoundException`.
A failed reload leaves the pending edit intact. Setting the argument to
`true` forces a fresh repository read for every strategy. Composed stores
keep their configured read preference, account and offline policy.
Changing envelope metadata also requires a fresh read to reject.

### Choosing a strategy

```csharp
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

services.AddObjectChangeTracking<IPerson>(ChangeTrackingMode.Property, "people");
```

| Strategy | What it remembers | Default rejection |
| --- | --- | --- |
| `Boolean` | A flag for generated scalar properties, plus baselines for supported unobserved values | Reload through the repository |
| `Property` | Each generated scalar's original value on its first edit, plus any needed baselines | Restore changed values locally |
| `Snapshot` | The original values of every supported property | Restore locally |

Omit the repository key to set a contract-wide default. A named registration
takes precedence. A direct TCP client can set `TcpRepositoryOptions<T>.ChangeTrackers`.
The property and snapshot strategies fall back to a reload for unsupported
layouts. A successful local restoration returns the original revision. A
later save can conflict with a newer version in storage.

For a custom strategy, register a factory per contract or repository with
`services.AddKeyedSingleton<IObjectChangeTrackerFactory<IPerson>, MyTrackerFactory>("people")`.
The factory creates one independent `IObjectChangeTracker<IPerson>` per
draft using `IObjectChangeContext<IPerson>`. The context supplies the
entity and its authorized reload operation. Implement `PropertyChanging`
to capture originals before generated assignments, or use the default
implementation that calls `MarkChanged()`. Ensure `IsChanged` also covers
any edits that bypass generated setters. Keep tracker callbacks local
and free from exceptions. Use the context's reload operation when you
cannot reconstruct an original.

### Saving a collection

Filter a materialized collection in the application before calling
`SaveManyAsync` to send only pending edits. This is an in-memory filter.
It never becomes a database predicate or an index.

```csharp
var changes = loadedPeople.Where(person => person.IsChanged).ToArray();
if (changes.Length != 0)
{
    var accepted = await people.SaveManyAsync(changes, cancellationToken);
    // Replace the submitted drafts with the returned items in input order.
}
```

A batch can share a commit across many edits. Observe the repository's
batch size and atomicity limits. Calling `SaveManyAsync` on the whole
collection still gives every submitted row the repository's revision
and comparison checks.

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

An eligible compressed string can reuse its encoded representation on an unrelated edit. Reuse avoids a getter, recompression and unnecessary model calls even when the title change still requires a durable write. Whole-envelope encryption does not acquire byte-comparison eligibility. See [compression and lazy access](storage-text-search.md#compression-and-lazy-access).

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
