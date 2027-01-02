<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Envelope serializer registration

For [server searches](tcp-repository.md#server-side-search), enroll the same contract, implementation types and serializer on the host as the deployed data requires. [Search indexes](indexes.md) hold normalized scalar values. The serializer still owns complete objects. Only opt a decoder into retained values if it consistently returns the same indexed properties for the same bytes.

## Serializer packages in the next build

Preview.25 separates the MessagePack provider from the repository. Rebuild applications and extensions with one matching set of InterfaceDB packages. Update [namespace imports](namespace-hierarchy.md) and check references to types that have moved between assemblies.

| If you are building | Reference | What it supplies |
| --- | --- | --- |
| A repository application using the default format | `InterfaceDB` and your storage provider | Registration of the built-in MessagePack envelope and existing field and protocol formats |
| A serializer or a contract-only library | `InterfaceDB.Core.Abstractions` | `IStoredContract<T>`, envelope, revision and serializer interfaces without either serialization library |
| Code that constructs the default serializer directly | `InterfaceDB.Serialization.MessagePack` | `BinaryObjectSerializer<T>` for IDB6 envelopes and `BinaryValueSerializer<T>` for standalone values |
| An application using Protobuf envelopes | [InterfaceDB.Serialization.Protobuf](protobuf-serialization.md#explicit-schema-and-registration) | Explicit field numbers and type IDs through `ProtobufSchema<T>` |

The two serializers depend independently on the shared contracts. The main
`InterfaceDB` package still brings in the MessagePack provider transitively. Selecting
Protobuf changes the envelope for the selected database key. It does not convert
existing records or change the independently versioned TCP frame, checkpoint, sync
metadata or encrypted-field payloads. The opaque TCP path forwards the encoded bytes
directly. Keep the same serializer and schema wherever an endpoint reads those bytes.

Use regular public properties for the default name-based mapping. Mark a runtime-only
property such as `Envelope` with `System.Runtime.Serialization.IgnoreDataMember`.
Keep any existing numeric field keys, union tags, custom formatters and wire names
when reopening a store. Removing an application's format attributes without checking
the encoded shape can change its data format.

## Upgrading MessagePack

Preview.25 uses MessagePack 4.1.2. The default writer still emits the
IDB6 header and the same envelope fields. Rebuild every consumer and custom formatter
against the matching library. The [v3 to v4 migration guide](https://github.com/Cysharp/MessagePack-CSharp/blob/03a9ced9a7900f403f64e0de2a380c66245a8e9d/doc/migrating_v3-v4.md)
covers the new buffer API, formatter factories and attributes.

* Declare private-access MessagePack types and their containing types as `partial`.
  A union root uses `[MessagePackObject]` and `[UnionTag<T>(number)]`. Keep the
  previous numbers. Regenerate application formatters and rebuild extensions.
* For stored objects the resolver accepts old omitted members and nullable
  placeholders. The runtime type allowlist, depth and input limits remain in force.
  Test a copy of your actual contracts in both directions. Include nested collections,
  explicit keys and migrations. In particular, test collections with `[DataContract]`
  against representative data before upgrading.
* A new [compressed string](storage-text-search.md#existing-stores) is a schema
  change even when the outer header stays the same. Both built-in providers preserve
  its field table. An application serializer must implement `IStorageFieldTableSerializer`
  before it can store such a contract.

## Preview.11 serializer registration

The public providers resolve `IObjectSerializer<TContract>` by database key. Register the
selected serializer before registering the provider, using the same
`IDbContractConfigDto<TContract>.EnvelopeDICacheKey`. Each key selects one serializer;
different keys can select different implementations.

```csharp
IRevisionObjectSerializer<IMyContract> serializer = configuredSerializer;
services.AddKeyedSingleton<IObjectSerializer<IMyContract>>(
    contractConfig.EnvelopeDICacheKey, serializer);
services.AddSegmentCoreRepository<IMyContract>(
    contractConfig, runtimeTypeAllowlist: allowedTypes);
```

The file provider uses the same keyed serializer pattern. A custom serializer controls
envelope payload bytes; provider-owned segment headers, journals and catalogs retain their
own formats. Existing MessagePack defaults and stored formats are unchanged.

## Required behavior

A writable repository requires `IRevisionObjectSerializer<TContract>`, which extends
`IObjectSerializer<TContract>`. Implement serialization, deserialization and revision reads
while preserving identity, version, revision, encrypted fields and extension metadata.
The repository supplies committed revisions; the serializer must round-trip them exactly.

Custom serializers are trusted application services. Their implementation must enforce
appropriate decoding bounds and allowed runtime types. If a singleton serializer serves
several repositories, it must support concurrent callers.

## Optional read capabilities after preview.18

Existing implementations continue to work without either capability. Register the
serializer once with the same database key. These capabilities are discovered on
that instance and require no provider-specific registrations.

- Implement `IParallelEnvelopeDecoder` only if independent record reads, entity
  construction, callbacks and custom formatters are safe to run concurrently.
  `SupportsParallelReads` also requires a compatible envelope lifecycle. The
  repository keeps rotation-aware reads sequential within a batch. Select
  `StoragePolicy.MaxReadConcurrency = 1` to serialize decoding within a single
  batch. Separate callers may still read concurrently.
- `IKeyAwareEnvelopeDecoder<TContract>` receives the expected key with the
  owned payload. Treat it as an allocation hint. Reuse it only after checking
  the complete stored key. A mismatch must return the actual encoded identity
  or throw. SegmentCore and Atlas compare that identity using ordinal equality.
  Contextual and rotation-aware reads continue through their existing methods.
- SegmentCore and Atlas can decode up to 256 keys per worker, capped at eight
  workers and the provider's streaming limit. A recorded body above 4,096 bytes
  returns the repository to conservative windows until reopen. Low-memory
  settings also cap windows at 64 keys. The first indexed candidate is still
  read separately so an early match can stop the enumeration.

A cached read still produces an isolated copy of the committed state. A change to
one copy becomes visible to later readers only through a successful save.
In the same eligible read windows, a batch of at least 512 keys with no
duplicates can probe the built-in envelope cache in parallel. Workers keep
each weak hit alive until its copy is complete. A missing entry still loads
from storage. A custom cache is probed sequentially within that batch.
The repository returns results in request order.

See the [comparison of MessagePack and Protobuf](serializer-performance-20261212.md)
and [indexed reads and cache costs](indexed-reads-20261212.md).

## Encryption and authenticated context

When using [scoped encryption](scoped-encryption.md), pass the plain revision-aware serializer
to `TcpRepositoryOptions<T>.Serializer`. The adapter wraps it once after account approval and
shares that binding with the managed cache. Leave the separate encryptor unset. The manual
registration below applies when you configure your own encryption.

`EncryptingObjectSerializer<TContract>` now accepts any revision-aware serializer:

```csharp
var encrypted = new EncryptingObjectSerializer<IMyContract>(
    serializer, encryptor, maximumPayloadBytes: 4 * 1024 * 1024);

services.AddKeyedSingleton<IObjectSerializer<IMyContract>>(
    contractConfig.EnvelopeDICacheKey, encrypted);
services.AddSegmentCoreRepository<IMyContract>(
    contractConfig, encryptor: encryptor, runtimeTypeAllowlist: allowedTypes);
```

Register the fully configured wrapper when overriding the serializer registration.
Use the same encryptor instance for the serializer and envelope lifecycle. Providers do
not automatically add encryption around a custom serializer registration.

`IContextualObjectSerializer<TContract>` allows wrappers to receive authenticated storage
context for writes, reads, revision checks and rotation-aware reads. Provider helpers now
dispatch through this interface instead of checking for one concrete encryption wrapper.
Implementations expose their encryptor policy and preserve the supplied context.

The two-argument constructor accepts `IBoundedRevisionObjectSerializer<TContract>`,
including the built-in MessagePack and Protobuf providers, and inherits its payload limit. For
another revision serializer provide an explicit positive limit. Stream operations
enforce the same bound.

### Optional provider capabilities

- `IFieldValueCodecProvider` supplies the codec for the plaintext of individual
  encrypted fields. Without it the existing MessagePack field format applies.
  A replacement must use the declared property type and preserve the encoding
  across reads, writes, validation and key migration. Changing that encoding
  requires converting the stored fields.
- `IContractMigrationCodec` reads and writes contract migration steps. File,
  SegmentCore and Atlas use the registered serializer's capability for an upgrade.
  An unsupported serializer fails the upgrade before application migration code runs.
- `IScalarSnapshotPolicy` lets a serializer declare where copying plain scalar values
  preserves decoding semantics. Leave it out for custom callbacks or transformations.
- `ISerializedMemberPolicy` controls which members to omit from comparisons. Set
  `MemberPolicy` on notification or three-way merge options for a custom mapping.
  The default recognizes both `IgnoreDataMember` and MessagePack's `IgnoreMember`.

## Sharing with the TCP connector

`AddTcpRepository(options, databaseKey: "remote", serializerKey: "format")` selects an existing
keyed `IObjectSerializer<T>` registration. Direct construction accepts `options.Serializer`.
The same instance can serve storage and TCP. This shares serialization, not database state:
the connector does not create a local database. See [TCP serializer configuration](tcp-repository.md#reusing-the-configured-envelope-serializer--preview11).

## TCP serialization passes

For an ordinary TCP repository write, the client prepares the envelope and calls its selected
serializer once. The TCP frame carries those bytes as a binary payload; the host writes that
payload to SegmentCore unchanged. It does not deserialize the object and serialize it again
just to store it.

On reads, the client deserializes each received record once within the operation. Indexes,
queries, revision checks and metadata acknowledgements reuse that materialized snapshot.
Saving an edited object performs one new serialization for the new stored representation.
The online repository currently loads a fresh bounded snapshot for each operation, so a new
operation can deserialize records again to observe current remote state.

Transport frame encoding is separate from envelope serialization: it encodes commands, keys,
limits and binary payload fields without interpreting domain objects. Encryption and buffer
copies also do not imply another envelope serialization pass.

A versioned host can independently deserialize a payload to validate its contract before
accepting a write; it still stores the validated bytes without re-encoding them. A migration
that changes a stored representation, or a write to another database with its own authenticated
encryption context, has its own necessary serialization work.

Call-count tests cover the default MessagePack format, Protobuf, a custom test format and
encrypted variants. They check ordinary writes/reads, batches, indexed queries,
conflicts, deletes, metadata acknowledgements, deltas and pub/sub hints.

## Format changes and migrations

### Serializer capabilities in preview.24

`ICanonicalObjectSerializer<T>` supplies deterministic logical bytes for integrity
comparisons across application builds. `BinaryObjectSerializer<T>` implements it:
the canonical runtime type identity omits assembly versions, while the serialized
values, keys, contract version, revision and extension metadata remain covered.
This auxiliary encoding is not a replacement storage format. Ordinary `Serialize`,
deserialization and TCP payloads are unchanged. Custom serializers can implement
the capability using their own format and value semantics.

`ICommittedEnvelopeInventory<T>` exposes a fresh physical File inventory independently
of the application cache. It does not initialize watchers, hydrate objects, rotate
encryption keys or publish events. Its caller must hold provider exclusion while
enumerating and capturing committed snapshots; it is not an independent transaction.

File coordinator leases now use exclusive handles with delete-on-close. Abandoned
leases can be reclaimed after an exclusive open proves that their holder is gone;
age alone is never proof. Existing live exclusive leases remain protected. This
changes recovery after process termination, not commit durability or conflict checks.

Before acquiring File writer or migration leases, the coordinator validates exclusive
handle enforcement through `IFileLeaseValidation`. The default
`PlatformFileLeaseValidation` tests a uniquely owned file in the actual storage directory
and accepts only the platform's sharing-conflict error. Disabled Unix .NET file locking
or a successful competing exclusive open fails closed. A successful check is cached per
coordinator, so normal writes do not repeat this probe; failed checks remain retryable.
Read-only use does not run the writer probe. DI can supply another implementation that
proves equivalent exclusion. Network filesystems across hosts and mobile devices still
require qualification; this cannot exclude an unaware process that ignores locks.

File key lookup and scans also tolerate a payload deleted after catalog lookup but before
the file is opened. Already materialized results remain stable committed copies. Missing
directories, missing serializer dependencies, corruption and other I/O errors still fail.

Provider registrations also expose `RepositoryCompatibilityAlias` ownership metadata
so repository composers can redirect their own aliases without removing application
replacements or aliases belonging to another configured database.

Repository composers can expose the optional `IRepositoryDataAvailability` capability.
After initialization, consumers that reconcile whole datasets or perform authoritative
exports must require `IsDataComplete` (or call `RepositoryDataAvailability.RequireComplete`).
An incomplete query result cannot prove that an absent record was deleted. This is a
provider-neutral contract; it adds no migration policy or background work to ordinary
repositories. Ordinary providers that do not expose the capability retain their
existing behavior.

### Changing the stored format

Registering another serializer does not convert existing files. Keep existing databases on
their configured format, or perform an explicit verified conversion.

In the [December comparison](serializer-performance-20261212.md#existing-stores-and-timestamps),
the default MessagePack mapping read `DateTime` values as UTC. Local wall times
were converted to UTC, while unspecified values kept their ticks. The tested
Protobuf mapping retained `DateTime.Kind`. For a format conversion, test actual
application types, date handling, nulls and existing encryption profiles.

The optional [Protobuf serializer](protobuf-serialization.md) also works on TCP.
A gRPC transport remains separate work. The Protobuf provider does not implement
`IContractMigrationCodec` and uses the default encrypted-field encoding. Read the
[upgrade limits](protobuf-serialization.md#compatibility-and-migration-boundaries)
before changing an existing contract.
