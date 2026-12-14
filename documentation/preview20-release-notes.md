# InterfaceDB 1.0.0-preview.20

Preview.20 adds account-aware repositories, optional per-dataset encryption and
resumable key migration. It also strengthens backups, restores and local rollback
checks. The ten packages target .NET 10 and use the MIT license. Install the modules
you need at matching versions.

See [all ten packages, verification results and signed archive hashes](preview20-validation.md).

```sh
dotnet add package InterfaceDB --version 1.0.0-preview.20
dotnet add package InterfaceDB.Storage.SegmentCore --version 1.0.0-preview.20
```

## Choose who can read a repository

For private notes, add the declaration to the stored interface and register that
interface on the trusted server.

```csharp
using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;

[StorageAccess(StorageAccessMode.User)]
[StorageScope(VersionTag = "1.0.0")]
public interface INote : IStoredContract<INote>
{
    string Text { get; set; }
}
```

Use `TcpStoreRegistration.ForContract<INote>` for direct TCP or
`ManagedSetupRegistration.ForContract<INote>` for a server-managed setup.
The host authorizes the operation and selects the dataset before transmitting records.
A user-scoped device receives only that user's data. On a shared device, each
account keeps its own cache, sync cursor and pending edits. Dispose the current
repository and subscriptions at sign-out.

| Access mode | Dataset |
| --- | --- |
| `User` | The authenticated authority and stable account ID |
| `Membership` | An authorized membership such as a family, tenant or team |
| `Shared` | A dedicated shared partition for the identity authority |

[Configure repository access](repository-access.md) with JWT, native accounts or
a custom provider. The provider supplies an `ISecurityIdentity`. Certificate-only
sessions have no account identity for these modes. Existing unannotated
registrations keep their policy. For ownership checks on stored fields, continue
using the [contract policy](data-access-policies.md). Do not combine those fields
with a repository-level declaration on the same interface.

## Upgrade from preview.19

1. Back up the database, keys and any separately protected verification state.
   Rebuild clients and hosts with matching packages. Update the host before enabling
   new access declarations. Plain embedded storage continues to work without login.
2. Before changing the access declaration, reconcile pending edits under the original
   login. Verify the account and expected inventory for each partition. Existing
   subject partitions remain addressable with the same authority and account ID.
   An explicit Shared partition starts separately from legacy unrestricted data.
   New account directories do not adopt or delete legacy device caches.
3. Enable `TcpRepositoryOptions<T>.ScopedKeys` only after provisioning a key ring
   for each approved dataset. Existing encryption settings remain unchanged when
   the option is absent. The application provides the keys. Records and encrypted
   fields retain their own authentication and gain dataset binding.
4. To convert existing context-bound ciphertext, pause ordinary writers and run
   [key migration](scoped-encryption.md#upgrade-an-existing-store) before initialization.
   Migrate the remote dataset once and each activated cache separately. Keep the
   previous keys available through verification and recovery. Rerun interrupted
   migrations with both key sets. A verification pass with the new keys alone
   should scan the expected record count and rewrite zero records.
5. Reopen, verify values and pending operations, then resume synchronization.
   Older readers cannot open the new scoped ciphertext. Prevent older writers from
   rejoining. For subsequent rotations use `MigrateKeysAsync` with the new active
   key and historical keys in the same ring. Scoped reads leave historical
   ciphertext in place until maintenance.

For a fresh database, provision the approved keys and initialize normally. Adding
a package alone never runs a key conversion or changes a contract version.

## Storage protection and recovery

- File, SegmentCore and Atlas support an optional `IRecordRollbackAnchor`. Keep its
  trusted state independent of the database. Enroll an existing store from a known
  good baseline. A party able to restore both copies can defeat this protection.
- SegmentCore and Atlas apply stricter checks when publishing backups and restores.
  Check filesystem support and service-account permissions on the target system.
- For older contextless or typeless records, use the separate offline conversion
  procedure on a trusted copy before enabling scoped encryption. See
  [security maintenance](security-maintenance.md) and [validation](security-validation-20261214.md).

## Known limits

**Windows File peer writes.** An overlapping open file can cause an intermittent
access-denied failure during replacement. Keep the store and journal together,
reopen under the same account and verify the outcome before retrying. See the
[known issue and recovery procedure](preview19-validation.md#known-windows-file-issue-during-peer-updates).

[Stable 1.0 qualification](roadmaps.md#stable-10-release-gate) still requires
physical power-loss evidence. Validate representative workloads and target
filesystems before deployment.
