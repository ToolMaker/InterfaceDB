# InterfaceDB 1.0.0-preview.21

[NuGet](https://www.nuget.org/packages/InterfaceDB/1.0.0-preview.21) · [Package inventory](../Scripts/PackageProjects.json) · [Upgrade from preview.20](#upgrade-from-preview20)
· [Verified packages and test results](preview21-validation.md)

## Project direction

We plan to move engine development to Rust. Long-term support for this C# repository is undecided.
We have set no retirement date or Rust release date. Compatibility with a future Rust engine and
any migration path are still open decisions.

Preview.21 runs on managed .NET 10. It requires no Rust toolchain, native engine or new server.
The [module guide](engine-modules.md) maps C# responsibilities to possible future Rust modules.

## Upgrade from preview.20

1. Back up existing stores. Set every direct InterfaceDB reference to `1.0.0-preview.21`.
   Keep matching host and client packages for TCP deployments.
2. Applications using File or Memory can reference `InterfaceDB`. Atlas and SegmentCore now
   install independently. **If you use both, explicitly reference both provider packages.**
   Check for code that previously picked up SegmentCore through Atlas.
3. Restore, rebuild and republish the whole application. Ship the dependency manifest and all
   restored libraries. Copying only `Idb.Libraries.dll` would omit the new dependencies.
4. Reopen a representative copy and check reads, an update, notifications and a restart before rollout.
   The module split keeps the existing .NET contract names, persisted formats and revision rules.
   It requires no data migration. Changes to [account boundaries](repository-access.md) or
   [encryption keys](scoped-encryption.md) have their own upgrade procedures.

```powershell
dotnet add package InterfaceDB --version 1.0.0-preview.21
# Add the providers your app uses.
dotnet add package InterfaceDB.Storage.SegmentCore --version 1.0.0-preview.21
dotnet add package InterfaceDB.Storage.Atlas --version 1.0.0-preview.21
```

## What changed

- **Core and storage.** The C# repository API still uses `IRepository<TContract>`.
  NuGet restores five new modules with `InterfaceDB`. They separate indexing, ordered reads,
  revisions, storage contracts and physical File and Memory operations. See the
  [module map](engine-modules.md) and [checks before the version bump](engine-modules-validation.md).
- **Memory repositories.** Choose [memory-only, write-through or write-behind](memory-repository.md)
  per registration. Memory-only contents disappear on restart. Write-behind acknowledges an
  in-memory edit before persistence, so a crash can lose pending edits. Use write-through
  when the backing stores must confirm each save.
- **Notifications.** Existing callbacks continue to work. You can also
  [inject a handler](repository-notifications.md#inject-a-local-handler) and dispose its subscription.
- **TCP record access.** With [record access](tcp-record-access.md), the host retains the
  storage envelope and returns the ID, revision and approved fields. Explicitly configure both
  endpoints, the field selection, the data policy and the host write policy. Upgrading alone
  keeps the existing protocol. Review old caches and pending edits before changing a deployed alias.
- **Networking.** Choose [direct routing, peer relays or managed servers](network-managers.md).
  The two optional managers share a library. Installing packages alone does not start routing.
- **Correctness.** [Regression tests](engine-modules-validation.md#corrections-found-during-validation)
  cover Windows file replacement with overlapping readers, fallback when a custom index
  declines a query, and the distinction between restore timeouts and caller cancellation.
  An external file handle can still block replacement.

## Package selection

The ten existing package IDs remain available. The five engine modules and three networking
libraries bring the coordinated set to 18. Install only what the application uses.

| Requirement | Package |
| --- | --- |
| C# repositories, File, Memory and direct network manager | `InterfaceDB` |
| Independent log providers | `InterfaceDB.Storage.SegmentCore`, `InterfaceDB.Storage.Atlas` |
| Authentication and online TCP access | `InterfaceDB.Authentication`, `InterfaceDB.Transport` |
| Repository composition and conflict resolution | `InterfaceDB.Repositories`, `InterfaceDB.ConflictResolution` |
| Managed and peer transport, optional Atlas integration | `InterfaceDB.Transport.Repositories`, `InterfaceDB.Transport.Atlas` |
| Optional Protobuf serializer | `InterfaceDB.Serialization.Protobuf` |
| Peer routing or managed server routing | `InterfaceDB.Networking.P2P`, `InterfaceDB.Networking.DynamicServers` |
| Shared dependency of the two optional managers | `InterfaceDB.Networking` |
| Core dependencies restored automatically | `InterfaceDB.Core.Abstractions`, `InterfaceDB.Core` |
| Storage dependencies restored automatically | `InterfaceDB.Storage.Abstractions`, `InterfaceDB.Storage.File`, `InterfaceDB.Storage.Memory` |

[InterfaceDB Studio](studio.md), including its MAUI Blazor Hybrid viewer and
[reporting UI](cache-and-groups.md), is available from source separately.

This is a preview. See the [remaining qualification work](roadmaps.md#remaining-work)
for physical power-loss testing, application soak tests and device coverage.
