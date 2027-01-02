<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Sharing scalar values across serialization and search

These switches can be set independently. They start disabled. They do not change field IDs, map ordering, stored format, encryption settings or durability. No changes to application setters or declaration order are required.

| Where | Switch | Effect |
| --- | --- | --- |
| Embedded repository | `StoragePolicy.CaptureSerializedIndexValues` | Feed the contract indexes from the same typed values used to encode an eligible MessagePack record. |
| Embedded index rebuild | `StoragePolicy.UseScalarEnvelopeReads` | Rebuild volatile contract indexes without constructing eligible entities in metadata-only mode. |
| Native TCP client | `TcpRepositoryOptions<T>.UseScalarEnvelopeReads` | Validate eligible opaque payloads for keyed updates and batch acknowledgements without creating an unused application entity. |
| TCP search host | `TcpSearchOptions.UseScalarEnvelopeReads` | Read only the scalar keys needed by the approved host index while validating the whole payload. |
| TCP search host | `TcpSearchOptions.RetainUnchangedIndexEntries` | Keep equal scalar keys during updates. This can change the first result or page boundary for tied keys. Leave disabled when callers rely on the previous ordering. |

## How the write path works

Register the ordinary serializer and the runtime type allowlist at the composition root. Pass the policy to the repository registration.

```csharp
var policy = StoragePolicy.Default with
{
    ObjectCacheMode = StorageObjectCacheMode.MetadataOnly,
    CaptureSerializedIndexValues = true,
    UseScalarEnvelopeReads = true
};
services.AddBlockRepository(config, storagePolicy: policy,
    runtimeTypeAllowlist: new(typeof(Player)));
```

The writer binds property names to slots once for each eligible type. The compiled MessagePack writer visits each persisted property in its existing order. A typed local supplies both the encoded value and its index slot. It transfers both buffers to the engine. A failed commit publishes neither. Runtime implementation indexes and unsupported layouts use the ordinary getters. The repository still validates user-defined getters before a commit.

When a local changed-event subscriber needs a comparison, both committed snapshots can supply the values if the index covers every compared scalar. A missing baseline, custom comparer, member policy or unindexed field requires the ordinary snapshot comparison. Each delivered object is still an isolated copy. This stores no assignment flags on entities.

## How the read path works

The serializer can decline the request at binding time or for a specific payload. The ordinary decoder remains authoritative. The fast path accepts only a complete recognized layout with the expected physical key and version, an enrolled type and a valid revision. The repository verifies the revision against the directory and the durable floor. Returned domain objects still go through normal deserialization. Projected records keep their access controls and view decoder.

Supported layouts are deliberately narrow. Use sealed plain classes with direct public auto-properties and no custom formatting, callbacks or computed accessors. The current scalar fields are strings, 32-bit and 64-bit signed integers and booleans. Byte arrays may be present outside the index. The MessagePack model must exclude the envelope from the object map. For Protobuf, use a complete explicit `ProtobufSchema<T>` with `supportsRetainedIndexValues: true`. Missing default-valued tags and custom models fall back. The Protobuf writer uses its ordinary path.

## Embedded index rebuilds

Set `ObjectCacheMode = StorageObjectCacheMode.MetadataOnly` and `UseScalarEnvelopeReads = true` on the storage policy for Titan, Orion, SegmentCore or Atlas. The setting applies when the repository has to rebuild its contract indexes. A valid persistent catalog can still avoid that scan entirely. A consumed row still becomes a detached application object through the normal read path.

The first scan can mix projected rows and fully decoded ones. Explicit cache overrides, application-defined implementation indexes, extension metadata and versions that require migration use the full path. A different lifecycle, retained editing, field encryption or protected storage also keeps ordinary processing. Projection accepts string-keyed MessagePack maps only after verifying the exact expected names and layout. Capturing values during encoding remains limited to the contractless writer.

## Extending a serializer

For custom codecs, implement the focused `IScalarEnvelopeReaderFactory<T>` or `IScalarEnvelopeWriterFactory<T>` only where values can be verified against the codec's own format. Never use a client-supplied secondary key as proof of the stored contents. A reader must validate unselected fields as well. An embedded index reader additionally implements `IScalarEnvelopeIndexReader` to provide the validated runtime type, implementation name, cache flag and revision alongside the ordered values. A writer must produce the same complete payload and transfer owned immutable scalar values in the requested order.

The [unchanged-save policy](unchanged-saves.md) and [write queue](repository-write-queue.md) are independent. Enabling projection does not acknowledge a write before its commit.
