# InterfaceDB 1.0.0-preview.19

Use the same version for each InterfaceDB package in your application. The ten packages
target .NET 10 and are MIT licensed. Install only the modules you use.

```sh
dotnet add package InterfaceDB --version 1.0.0-preview.19
dotnet add package InterfaceDB.Storage.SegmentCore --version 1.0.0-preview.19
```

**Known issue for peer repositories on Windows File storage.** A save can encounter
access denied while replacing a record. See the [recovery guidance](preview19-validation.md#known-windows-file-issue-during-peer-updates)
before retrying an affected write.

## Query two independent local repositories

An order can keep its purchase details while a query finds orders for customers who
live in a particular region today. On an `IOrder` storage interface, map its foreign
key to the current customer's property.

```csharp
// using Idb.Libraries.Abstractions.Attributes;
[StorageRelationship(typeof(ICustomer), nameof(ICustomer.Id), Name = "buyer")]
int? CustomerId { get; set; }
```

With one eligible registration per contract, the attribute supplies the mapping
automatically. For an embedded customer, place `[StorageRelationship(nameof(ICustomer.Id))]`
on the customer property. Use `AddRelationship` for explicit mappings, named store
selection and custom limits. An explicit mapping takes precedence when its name or
both property paths match for the same ordered pair.

Use `JoinAsync` for matching pairs or `WhereRelatedAsync` to return each qualifying
source once. The planner can reuse exact indexes. Results are buffered and validated.
These operations support direct local File, SegmentCore and Atlas repositories.
Each store keeps its own serializer, keys, revisions, notifications and writes.
No cascading changes, distributed transactions or remote joins are introduced.

Check the [access requirements](relationships.md#access-and-encryption) before
linking scoped data. Both sides must declare the same ownership criteria and
the local policy must authorize the read. A TCP login alone grants no local access.
See the [guide and limits](relationships.md) and [runnable example](../samples/InterfaceDB.Relationships/Program.cs).

## Upgrade from preview.18

- Check [native account grants](native-account-authentication.md#management-session-validity-and-operating-limits)
  for reserved claim names, including `role`. Custom relay validators must produce
  exactly one nonblank issuer and subject, each at most 1,024 characters. Authentication
  now declares a minimum dependency on Microsoft.Bcl.Cryptography 10.0.16.
- Check the [Protobuf metadata limits](protobuf-serialization.md#envelope-validation-after-preview18).
  Existing field numbers remain unchanged. MessagePack remains the default.
- SegmentCore bounds open read handles and concurrent read leases to 128 by default.
  Check `SegmentCoreReadOptions.MaximumOpenReadHandles` on constrained hosts.
- [Persistent cache freshness](local-remote-repositories.md#cache-freshness-across-restarts)
  and [optional peer metadata changes](peer-replicated-repository.md#optional-metadata-encryption-and-incremental-allocation-history)
  require explicit configuration. Existing defaults remain available.
- See [the December fixes](review-followup-20261212.md) for changes to indexed queries,
  detached reads, authentication budgets, storage recovery and TCP batch rejection.
  Review the [indexed read measurements](indexed-reads-20261212.md) and
  [benchmark settings](benchmark-profiles-20261213.md) when comparing performance.
  Benchmark profiles leave application defaults unchanged.

## Packages

| Package | Use |
| --- | --- |
| InterfaceDB | Core contracts, File storage, MessagePack and local relationship queries |
| InterfaceDB.Storage.SegmentCore | SegmentCore storage |
| InterfaceDB.Storage.Atlas | Atlas storage |
| InterfaceDB.Serialization.Protobuf | Optional Protobuf serializer |
| InterfaceDB.Authentication | Authentication providers |
| InterfaceDB.Transport | TCP client and host |
| InterfaceDB.Transport.Atlas | Atlas transport adapter |
| InterfaceDB.Repositories | Repository composition, synchronization and storage migration |
| InterfaceDB.Transport.Repositories | Managed and peer repository transport |
| InterfaceDB.ConflictResolution | Conflict resolution |

This is a preview. The [stable release checks](roadmaps.md#stable-10-release-gate)
include physical power-loss testing and platform qualification. Test upgrades with
representative data and a recoverable backup before deployment.
