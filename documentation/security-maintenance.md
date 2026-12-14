# Security maintenance

These controls are available from [preview.20](preview20-release-notes.md). Existing repositories retain their current formats and encryption settings. Nothing automatically trusts an old database or provisions a verification file on first read.

| Goal | Use | Responsibility |
| --- | --- | --- |
| Move existing context-bound ciphertext to a dataset key or rotate that key | [Scoped key migration](scoped-encryption.md) | Pause writers, verify the source, migrate each live copy and retain keys needed by backups and history |
| Restore a SegmentCore or Atlas backup | The provider restore API with its normal admission limits | Authenticate the backup, isolate the destination and retain the encryption keys |
| Detect an earlier value replayed at its original key | `StoragePolicy.RollbackAnchor` on the local repository | Protect the witness separately and plan recovery |
| Convert legacy encrypted or typeless records, or enroll an existing repository | `LegacyStoreMigration<T>` on a closed, trusted snapshot | Review the complete inventory, approve its digest, verify the new root and change configuration |

## Restoring a backup

Stop writers. Authenticate the manifest and files independently, for example with a signed backup catalog. SHA-256 detects a mismatch against a trusted manifest. Anyone able to change both the files and the manifest could supply new hashes. Keep historical encryption keys available outside the backup.

1. Use ordinary local directories with an existing, dedicated destination parent that other users cannot write to. Request a **new** destination. Keep free-space admission enabled and reserve room for staging, recovery and metadata.
2. Call the normal [SegmentCore restore](segment-core-storage-provider.md) or Atlas restore API. Both validate the inventory, stage the data privately, check required storage metadata and verify the candidate before publishing. If another process creates the destination first, the operation stops. The restore will never merge into it.
3. On Windows, check [the service account permissions](#windows-service-accounts) before cutover. Reopen the restored database in isolation. Check the integrity result, keys, revisions, encryption settings and expected application data before directing clients to it. For an anchored repository, check freshness against the independently retained witness. An older, authentic backup can still be stale.
4. A cancelled or failed run attempts to remove its own staging entries. After a process kill an unpublished private staging directory can remain next to the destination. Stop all relevant processes, establish ownership and inspect it before removal. Never recursively purge by a filename pattern. If the final directory exists after a reported error, validate it before retrying. A failure flushing the parent may follow publication.

On Windows the transfer code walks relative to open directory handles, rejects reparse points and multiple hard links, and publishes by handle without replacement. On Linux x86, x64, Arm and Arm64 it uses directory-relative no-follow opens, identity checks, private staging and a no-replace rename. Linux needs the corresponding kernel and filesystem support and access to `/proc/self/fd`. Link or identity failures stop the operation. Do not use a link to work around an error.

Keep the source immutable during the operation. Keep the parent and staging area under the service's exclusive control. The checks do not isolate another process with the service's own permissions, a hostile administrator or a compromised kernel. Portable fallback paths require trusted, exclusive directories. Network shares and mobile filesystems need separate qualification. These transfer checks apply to backup, restore and offline maintenance. They do not harden every file opened by a running application.

### Windows service accounts

Backups, restores and offline migrations use private staging. On NTFS the published directory and files keep the permissions from staging. By default the account running the operation and Local System have full control. A service account or the Administrators group can be absent even when the destination parent grants them access. A successful restore run as an administrator can therefore leave a service unable to open the database.

1. Prefer running the operation as the intended service identity. Keep the destination parent restricted throughout the operation.
2. If an operator must run it, keep the service stopped. Inspect the access control lists on the **published** directory, its subdirectories and files. Grant the specific service identity only the access its provider requires, including traversal and any required create, replace and delete rights. Review inherited permissions before applying them. InterfaceDB never automatically resets the permissions to those of the destination parent.
3. Test a reopen and normal operations as the service identity in isolation. Verify separate access to keys and the witness. Keep the witness trust boundary intact when changing database permissions.

## Detecting a replay at the same key

Encryption authenticates a record's context. It can still authenticate an older value from that same context. An optional **witness** keeps a separate, durable record of the expected bytes for each protected identity. Replaying an old encrypted value or resurrecting a deleted one then fails verification even if the encryption key and authentication tag are valid.

Provision a separate trusted directory in advance. Restrict the witness file and directory so a party able to replace database files or restore a database snapshot cannot also replace, truncate or restore the witness. Merely choosing a different folder on the same writable volume does not establish that separation. Use a separately protected implementation of `IRecordRollbackAnchor` if the local filesystem cannot separate these privileges.

### File witness requirements

`FileRecordRollbackAnchor` requires native, no-follow directory and file handles. Use a local Windows filesystem or Linux on x86, x64, Arm or Arm64 with `statx`, `/proc/self/fd` and working file locks. Leave .NET file locking enabled on Linux. Both creation and opening perform an exclusive locking check with a separate temporary file in the trusted directory. Allow the service to create and remove that probe. Existing witness files keep their format.

On platforms using the portable transfer adapter, including macOS, iOS and Android, the file witness throws `PlatformNotSupportedException`. Supply a separately secured `IRecordRollbackAnchor` if protection is required there. Ordinary storage and transfers in trusted, exclusive directories remain available. Do not silently remove a required witness.

Verification uses a shared read-only handle. Concurrent readers check the header and trusted tail and apply any newly committed frames before comparing fingerprints. SegmentCore and Atlas can verify a read batch, including missing keys, under one shared handle. Writes compare and durably commit under exclusive access. Asynchronous repository calls wait for a busy handle with bounded retries. Cancelling a read stops the wait. Once a provider has committed, caller cancellation cannot skip the witness update. A timeout or an inaccessible witness fails the operation.

Custom witnesses that implement only `Verify` and `Commit` continue to work through the default methods. For asynchronous storage implement `VerifyAsync`, `VerifyManyAsync` and `CommitAsync`. Verify every requested fingerprint, including absence, and report any failure to the caller.

### Provisioning and ordinary startup

Use a dedicated witness per independently recoverable store. For a **new, empty** repository provision it once during setup. `Create` requires a new file. The parent already exists.

```csharp
using Idb.Libraries.Implementation.Encryption;

FileRecordRollbackAnchor.Create(trustedWitnessPath);
```

At normal startup open the existing file, including on the very first application start. Set the effective policy at the composition root alongside your normal cache, notification, encryption and provider settings.

```csharp
var protectedPolicy = existingPolicy with
{
    RollbackAnchor = FileRecordRollbackAnchor.Open(trustedWitnessPath)
};
// Supply protectedPolicy as the local contract's StoragePolicy at registration.
```

- Supply the object in code. The setting is excluded from JSON. Leave it unset for the previous behavior. If the contract already specifies a witness, reuse that instance in policy overrides. A conflicting keyed policy causes registration or resolution to fail. Never fall back to an unprotected registration when opening a required witness fails.
- File, SegmentCore and Atlas repository paths support the option. File uses durable publication and locking. SegmentCore and Atlas disable the persistent plaintext search catalog while protected. Budget for hashing, current-byte reads, durable journal writes and a growing journal. Cache entries and retained edits use verified snapshots. A cached read does not scan the disk for later changes.
- The identity covers the storage provider, repository registration, contract, physical key and storage version. The witness keeps SHA-256 digests of exact stored bytes and a representation of absence. An update, deletion or encryption rewrite must match the expected prior state. Custom implementations must compare and replace **all** changes atomically and acknowledge only durable success.
- This checks individual records as they are used. A scan cannot prove that a missing key should have been returned. Preserve independently authenticated inventories when completeness matters. Do not mix direct engine writes, an older writer or a second unprotected application with an enrolled repository.
- A TCP client cannot attest to an opaque remote store using this option. TCP registration rejects it. Transport authentication, data partitioning, concurrent edit checks and the revision clock address different problems. Deploy the option only at a supported local repository boundary.

### Recovery

`RecordRollbackException` indicates that the observed bytes or absence disagree with the witness. A missing, invalid or inaccessible witness must also stop protected access. `RollbackAnchorCommitException` means the database operation may already be durable and the independent acknowledgment failed. That repository instance stops serving protected operations. A process interruption between the two durable writes can also leave the two sides out of step.

Stop writers and preserve both sides. Check application acknowledgments, trusted backups, the original protected journal and the last independently confirmed version. Resolve any uncertain write before a retry. Restore a verified matching pair or explicitly authorize an offline rebuild from independently authenticated data. Reopen in isolation and verify affected records before resuming traffic. **Never delete or recreate the witness just to clear a failure.** A party able to roll both sides back together defeats local replay protection.

## Offline inventory, conversion and enrollment

Build the [maintenance sample](../samples/InterfaceDB.LegacyMaintenance/Program.cs) with the application contracts, implementations, serializer and key provider you trust. Run the self-contained example first.

```powershell
dotnet run -c Release --project samples/InterfaceDB.LegacyMaintenance -- demo
```

The example writes synthetic encrypted records with an ephemeral key and verifies a strict reopen for all three providers. The unmodified `inventory` and `convert` commands target the example `INote` contract and plaintext MessagePack. They cannot guess an application's schema or keys. Do not put key material on a command line.

### Plan the change

1. Stop applications, writers and retained edits. Take a verified, closed backup of the entire original root and its external dependencies. Preserve the original separately. Approve the source's provenance before trying to open it. A contextless frame cannot establish its original identity.
2. Supply the existing registration, active version, provider layout, storage policy, keys and explicit implementation allowlist. When the original application passed its effective storage policy at registration, pass it to the converter as `sourcePolicy` too. Use `LegacyFileStoreAdapter` with the real extension and size limit, `LegacySegmentCoreStoreAdapter` with the original options or `LegacyAtlasCoreStoreAdapter` with the original options. The command works on one version of one logical repository. It does not change providers, upgrade a contract, merge unrelated data roots or copy historical versions.
3. Provision a private work directory, a separate source and a new destination with a trusted existing parent. Provide room for a private working copy and a staged result. The input is opened on the copy so engine recovery cannot write into the original. Both source reads and snapshot creation use the transfer adapter. A conflicting staging entry stops the copy. Scratch cleanup can leave a private directory if provider recovery replaced a copied file. Inspect any retained files before removing them. The destination must still pass strict verification before publication. Unsupported File sidecars or retained-history directories require operator review. Preserve them with the backup.
4. Run only the inventory first. Store its report securely. Review the number of records, revision floor, per-record status, revision, encryption version, typeless flag, field count, hashes and size. The report uses digests in place of physical keys and omits values and secrets. Digests can still disclose equality. A structural error stops the inventory. Any rejected row blocks conversion.
5. Compare the inventory with independent records of the expected dataset. Record the approved `InventorySha256` outside the database. Supply **that** digest to the separate conversion step. A digest taken from a new, unreviewed run defeats the approval check.

```csharp
using Idb.Libraries.Abstractions.Services.Migrations;
using Idb.Libraries.Implementation.Encryption;
using Idb.Libraries.Implementation.Maintenance;
using Idb.Libraries.Abstractions.Services.Serialization;

// Use your own INote configuration, trusted adapter, allowed implementation and keys.
var tool = new LegacyStoreMigration<INote>(
    config, adapter, new StoredRuntimeTypeAllowlist<INote>(typeof(Note)),
    privateWorkDirectory, keys: keyProvider);

var plan = await tool.InventoryAsync();
if (!plan.CanConvert)
    throw new InvalidOperationException("Review rejected records before continuing.");
// Export plan for review and end the inventory step.

// In a separate approved run, construct the same tool. A fresh witness is
// optional for an unprotected source. Supply one when enrolling or rekeying
// an already protected repository.
var witness = FileRecordRollbackAnchor.Create(newWitnessPath);
var result = await tool.ConvertAsync(newRoot, approvedDigest, newAnchor: witness);
```

The sample accepts these command forms after adapting it to the application. Choose `file`, `segment` or `atlas`. It exits with 0 on success, 2 for an inventory containing rejected records, and 1 on a command failure.

```powershell
dotnet run -c Release --project samples/InterfaceDB.LegacyMaintenance -- inventory segment $source $work
dotnet run -c Release --project samples/InterfaceDB.LegacyMaintenance -- convert segment $source $work $newRoot $approvedDigest
```

### Conversion boundaries

- The default reader supports the built-in MessagePack envelopes. For legacy typeless input it resolves only the explicitly allowed identities and reads a known envelope shape. It does not dynamically load an assembly named in the payload. Unknown types and unrepresentable payloads fail closed. Ordinary registration keeps legacy typeless input disabled.
- For a typed format such as Protobuf pass the application's plain, trusted `IRevisionObjectSerializer<T>` as `typedSerializer` with its model and approved implementations. The migration layer owns encryption. Leave that argument unset for MessagePack. A rewrite requiring a lossy round trip is rejected.
- For protected data provide the existing `IKeyProvider` and, if needed, `legacyKeyId`. Legacy contextless AES-GCM and selected fields are converted to context-bound frames under the active key. Existing valid v3 frames are retained. Conversion is not a forced key rotation. Plaintext input to an encrypted output requires explicit `allowPlaintextInput: true`. Without an encryption provider, permitted plaintext remains plaintext.
- Default limits are 64 GiB of snapshot files, 1,100,000 filesystem entries, 1,000,000 records and the configured maximum stored object size (normally 256 MiB). Plan storage and memory for inventory and verification. Do not disable admission to work around a failed review.

### Verify and switch over

The converter checks the approved inventory again, preserves physical keys and revisions, carries the revision clock floor forward, and reopens the staged result for strict checks before publication. There is no live import into the old repository and no replay of creation notifications. For enrollment the converter records file identities, lengths and digests before initializing the new witness. It checks them again before publication and leaves unrecognized entries for inspection. If a run fails after initializing it, isolate that witness with the failed output. Do not reuse it for another attempt.

Check `Verified` against the approved count and `Converted + Unchanged`. On Windows, follow the [service account checks](#windows-service-accounts) for the published root. Reopen using the **new root**, the **same registration identity** and the new witness when present. Keep runtime compatibility switches disabled. Check the expected objects, indexes and a test write on an isolated copy. Cut over only after validation and retain the old backup with its original keys and witness under the retention policy. If new writes have already been accepted, reconcile them explicitly before any rollback.

## Recovery procedures

These are operator decisions. Work on a copy and keep the affected repository isolated until the evidence supports reopening it. Preserve the failure category, capture time, package version, provider, backup identifier, counts and inventory digest in restricted incident records. Omit plaintext, serialized records, tokens, passwords and encryption keys.

### A key is unavailable

1. Stop writes, scheduled cleanup and key retirement for the affected store. Preserve the encrypted data, configuration, witness and trusted backups.
2. Check the configured key provider, its access rights and the active and historical key references. A temporary key-provider outage and an authentication failure require different investigations. Do not create replacement bytes under the identifier of a lost key.
3. Recover the exact historical key through the authorized provider or escrow process. Check the original provider, registration, contract identity, version and physical key on an isolated copy. A context mismatch can also cause authentication failure.
4. Verify strict decryption and the expected inventory. If the key cannot be recovered, assess which independently verified backups remain readable. There is no library override for a missing decryption key. Document any resulting recovery point and obtain approval before restoring an older dataset.

### Rotation stops partway through

1. Retain both the previous and current keys. Preserve the last known good backup. Check for a failed witness acknowledgment or uncertain write and follow [witness recovery](#recovery) first.
2. Resolve the reported cause, such as capacity, permissions or key-provider availability. Confirm the active key on an isolated copy. Do not loosen authentication to force a read.
3. Resume the [provider's rotation procedure](security.md#key-rotation-and-context-migration) with the same keys. An offline format conversion on its own does not rotate an already valid v3 frame.
4. Run the provider's integrity checks where available. Reopen in strict mode and materialize the full expected set. Validate that retained versions and backups will remain decryptable before retiring an old key.

### A backup or store is incomplete

1. Keep the incomplete store and original backup intact. Preserve operation logs and separate any abandoned staging directories from usable roots.
2. Check the authenticated inventory and expected revision history. Restore the last verified complete backup into a new destination. Never assemble a store by mixing checkpoint, transaction, segment or witness files from different snapshots.
3. Check provider integrity, complete record counts, expected identifiers and revision floors against independent evidence. Compare with the current trusted witness before deciding whether to use the candidate. Account for acknowledged writes since that recovery point.
4. Reconcile missing accepted changes through the application's supported recovery process. Escalate irrecoverable discrepancies for an explicit data-loss decision. Only then switch clients over and resume maintenance. Keep an audit record of the decision and the checks that passed.

See the [security guide](security.md) for the encryption upgrade sequence and the [validation record](security-validation-20261214.md) for coverage and platform limits.
