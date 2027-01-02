<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Scoped encryption and key migration

> **Preview.24.** See [the upgrade requirements](current-runtime.md) before using this guide with existing databases.

Available from [preview.20](preview20-release-notes.md). Upgrade the participating applications together.
Enabling `ScopedKeys` is an explicit storage change for an existing dataset. Read the
[upgrade steps](#upgrade-an-existing-store) before opening an existing store.

**Keep key purposes separate.** The keys below protect application records. The [protected TCP identity proof](tcp-record-access.md#hosting-and-key-lifetime) requires a separate signing key. An optional [TCP index checkpoint](local-search-indexes.md#tcp-host) also requires its own key. Restoring or forking a dataset requires a fresh checkpoint dataset version. A valid checkpoint never replaces an account or scope check.

## Choose the boundary

Start with a [stored interface and typed host registration](repository-access.md).
The host approves a dataset for the authenticated login. When you also configure
`TcpRepositoryOptions<T>.ScopedKeys`, the repository asks your application for one
rotating AES key provider for that dataset. The same process works with JWT, native
accounts and other providers that supply a trusted security identity.

| Interface declaration | Provision a separate key ring for | On a shared device |
| --- | --- | --- |
| `[StorageAccess(StorageAccessMode.User)]` | Each account in its identity authority | Alice and Bob use different keys and different local directories |
| `[StorageAccess(StorageAccessMode.Membership, "Family")]` | Each approved family within that authority | Family members need the same dataset keys. Their pending edits and cache directories remain separate |
| `[StorageAccess(StorageAccessMode.Shared)]` | Each explicitly shared dataset within that authority | Approved accounts use the same dataset keys and retain separate device caches |

For example, a child and a parent can share a calendar key while each uses a private notes
key. A new device receives only the records its login can access. A token refresh keeps
the same key selection. Switching accounts or groups requires a new repository and a new
application authorization decision.

**Existing defaults stay in place.** Access attributes alone select records. They do not
turn on encryption. Existing embedded and manually encrypted repositories keep their own
configuration. A repository without a declared access boundary cannot use this TCP option.

Each record still has its own authenticated AES-GCM frame. A save changes that record
without re-encrypting a whole account. Each `[EncryptedStorageField]` retains its own
authentication, including the field name. The adapter adds the approved dataset to the
existing provider, contract and record context. It uses the existing `IDBE` version 3
framing with a named key. The changed authentication context means older readers cannot
read the new ciphertext. Keep the deployment's database registration names, contract
identity and alias stable.

## Supply the keys

Use `IRepositoryKeyResolver` from `Idb.Transport.Repositories`. The application owns the
resolver and its `IRotatingKeyProvider` instances. The library borrows them for the
repository lifetime. It never derives an encryption key from a token, username, account
identifier or password.

For a trusted application that already holds the approved key providers, the built-in
`RepositoryKeyRingResolver` accepts a fixed set of entries. This example uses the
`INote` interface and registration in the [access guide](repository-access.md).
`approvedPartition` comes from a trusted policy decision. `notesRing` is an existing,
provisioned rotating provider. Run this setup in the composition root for that login.

```csharp
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Transport;
using Idb.Transport.Repositories;
using Microsoft.Extensions.DependencyInjection;

var scope = RepositoryKeyScope.ForApprovedPartition<INote>(
    connection.StoreAlias, connection.Manifest, approvedPartition);
IRepositoryKeyResolver resolver = new RepositoryKeyRingResolver([(scope, notesRing)]);

var options = new TcpRepositoryOptions<INote>
{
    Connection = connection,
    Contract = contract,
    RuntimeTypes = allowedTypes,
    ScopedKeys = resolver
};
services.AddTcpRepository(options, databaseKey: "notes");
```

The map rejects duplicate entries and reuse of a provider instance across scopes.
Provision independent key material for each scope even if two providers have different
object identities. Missing keys and unknown scopes stop the operation.

A device that learns its scope from the host can instead inject a resolver backed by its
own authorized key service. The following application interface is an example of that
service. It must verify the current login's right to use the requested key ring.
A protected device key store can also implement it for offline use.

```csharp
public interface IAuthorizedKeyStore
{
    ValueTask<IRotatingKeyProvider> OpenForCurrentLoginAsync(
        string scopeId, CancellationToken cancellationToken);
}

public sealed class NotesKeyResolver(IAuthorizedKeyStore store) : IRepositoryKeyResolver
{
    public ValueTask<IRotatingKeyProvider> ResolveAsync(
        RepositoryKeyScope scope, CancellationToken cancellationToken = default)
        => store.OpenForCurrentLoginAsync(scope.ScopeId, cancellationToken);
}
```

- `ScopeId` is an opaque lookup name built from the server alias, contract identity, access
  declaration and approved partition. It stays stable across ordinary contract versions.
  Use a separate key-store namespace for each deployment. Anyone who knows a scope ID
  still needs authorization to obtain keys.
- Provision a fresh random key and an immutable, non-secret key ID for each rotation.
  The provider supplies the active ID and resolves historical IDs only within this ring.
  A key ID from stored data is untrusted input. Never treat it as a vault path or a
  permission. Avoid names, tokens and other sensitive values in IDs.
- The TCP adapter resolves the provider after an authenticated session or a valid signed
  managed approval. Subsequent operations use that provider. Avoid network requests on
  every synchronous `GetKey` call. Dispose the repository and subscriptions at logout,
  then release any cached key material owned by your application.
- Key distribution, escrow, sign-out handling and revocation belong to the application.
  A shared dataset needs the same keys on every authorized device. A Windows credential
  on one machine alone cannot provision the other devices.
- Leave `Encryptor` unset. MessagePack is the default. For Protobuf, supply the plain
  revision-aware serializer and matching `SerializerEnvelopeFormat`. The adapter wraps
  the serializer once. An already encrypted serializer or a second encryptor is invalid.
  All encrypted fields require their authenticated record and field context.

## Use a managed cache

Build each deployed model from its own options with the same key policy. Use
`LocalRemoteRepositoryFactory.CreateFromServer` with the usual signed setup.

```csharp
var model = ManagedRepositoryModel<INote>.FromTcp(options);
await using var notes = LocalRemoteRepositoryFactory.CreateFromServer(
    authority, [model], installedNoteProviders, deviceCacheRoot, "notes", noteMapper);

// Run any planned key migration here, before initializing a fresh repository.
await notes.InitializeAsync(cancellationToken);
```

The managed adapter shares the approved contextual serializer with File, SegmentCore
or Atlas. The record context distinguishes the physical provider, so synchronize through
the repository APIs. Copying a TCP ciphertext file directly into a local provider fails
authentication. Both local-first and remote-first keep their normal synchronization,
conflict and offline-write rules.

A returning JWT login can use an existing cache only with its valid signed approval,
matching account and available keys. A fresh native or custom-provider login needs
online approval. The compatibility entry point without a signed lease requires live
approval to bind scoped encryption on a fresh repository. A stored partition hint is
insufficient. See [account checks and offline use](repository-access.md#what-reaches-the-device).

Trusted custom remote adapters implement `IRepositoryCachePartition` and
`IApprovedRepositoryEncryption<T>`. Recheck the current account before returning
the approved contextual serializer. A custom local adapter registers the appropriate
keyed `IEncryptionKeyMigration<T>` capability. Unsupported adapters must refuse
maintenance. The built-in migration expects InterfaceDB's scoped encryptor and its
revision-aware encryption wrapper.

## Upgrade an existing store

**Run key migration as a controlled startup step, before normal initialization.** This
does not change the contract version. No application data is rewritten merely because
the library was updated.

1. Identify the approved dataset and all of its copies. Verify ownership and take a
   recoverable backup including any independently protected rollback state. Earlier v3
   frames authenticate the record context but cannot prove who owned the data before
   dataset binding. Never use this operation to sort unpartitioned data into accounts.
2. Check the source format. The upgrade accepts the existing context-bound AES-GCM
   `IDBE` v3 records and context-bound encrypted fields, using a named or unnamed
   previous key provider. Plaintext, unframed data, earlier ciphertext formats and
   unbound fields are outside this operation. Preserve the original and see the
   [format checklist](current-runtime.md).
3. Prepare the same alias, contract, serializer, deployed versions and runtime-type
   allowlist. Enroll each new key ring and keep its key ID and material stable during
   a run. Pause older clients, background writers and synchronization for this dataset.
   If a host validates plaintext through a version callback, prepare it to validate the
   planned transition before migrating. An opaque host can continue storing bytes.
4. Use a fresh repository configured with `ScopedKeys`. Migrate the remote dataset once
   with maintenance credentials allowed to read, enumerate and write durable records.
   Migrate **each existing local cache** with its own original provider. Keep the
   previous keys available to the maintenance process only. A clean installation with
   no activated cache can initialize normally after the remote upgrade.
5. Verify each result against the expected live record count. Run a second pass without
   the previous provider. Expect zero rewrites. Reopen with the target keys, verify
   representative values and pending edits and then resume synchronization. Remove the
   one-time startup step after verification. Block obsolete clients from writing again.

### Moving from preview.19

Separate a change of access policy from a change of encryption keys. For example, a
TCP store using `SubjectDataAccessPolicy` can switch to a typed User registration
while keeping the same partition if the authority and account ID stay the same.
Verify the partition and expected inventory before migrating. A new Shared declaration
creates a separate partition. An empty result there does not migrate unrestricted data.

If the update also introduces an access declaration on a managed device, synchronize
pending changes with the previous client first. The new account-specific directory
does not adopt a legacy cache. Keep any unsynchronized copy until it has been
reconciled under its original account. See [upgrading repository access](repository-access.md#upgrade-and-protection-of-existing-data).

The Windows upgrade check wrote encrypted data with the published preview.19
packages, then reopened it with the new adapters. It covered both MessagePack and
Protobuf, including encrypted integer and nullable text fields.

| Source | Records | Verified after migration |
| --- | ---: | --- |
| File, SegmentCore and Atlas, each with both serializers | 192 | Indexed lookups, original values and revisions |
| JWT over TLS with two subject partitions using identical record keys | 32 | Both accounts retained their own values and revisions |
| TCP with 137 records per account and serializer, page limit of 32 | 548 | All pages migrated with the original record IDs, values and revisions |

The repeat pass with only the new keys rewrote zero records in each case.
In separate interruption tests, the process exited between commits without disposing
the repositories. On restart each of six local stores skipped seven completed records
and converted the remaining 25. Each of four TCP partitions skipped three and converted
the remaining five. All values and revisions matched. This covers process interruption
between commits. Power loss during a disk write needs separate qualification.
These checks used dedicated test stores. Verify the inventory of each actual installation.

### Direct TCP and keyed DI

```csharp
var change = provider.GetRequiredKeyedService<IEncryptionKeyMigration<INote>>("notes");
var result = await change.MigrateKeysAsync(previousKeys, cancellationToken: cancellationToken);
var check = await change.MigrateKeysAsync(cancellationToken: cancellationToken);
if (check.ReencryptedPayloads != 0 || check.ScannedPayloads != result.ScannedPayloads)
    throw new InvalidOperationException("Key migration needs review.");
```

Compare `ScannedPayloads` to a trusted inventory as well. A zero count is meaningful
only when the selected dataset is known to be empty. Directly constructed
`TcpRepository<T>` exposes the same method. The previous provider can implement
`IKeyProvider` for a single unnamed key or `IRotatingKeyProvider` for existing named keys.
Supplying it never changes the reader used by normal application operations.

### Standalone File, SegmentCore or Atlas

An embedded store has no server to approve a login. The application must authorize
the account and select an already isolated directory first. Keep the directory and
database registration key stable for the migration. An attribute on its own cannot
isolate an embedded store.

Create the binding with `RepositoryKeyScope.ForApprovedPartition<T>` using trusted
application configuration and the approved partition. Resolve its ring with
`IRepositoryKeyResolver.ResolveAsync` and call `scope.CreateEncryptor(ring)`.
For File, register that encryptor with `AddInterfaceDbEncryption(databaseKey, encryptor)`
before `AddFileRepository`. For SegmentCore or Atlas, pass it as the `encryptor` argument
to `AddSegmentCoreRepository` or `AddAtlasCoreRepository`. If you supply an explicit
serializer, wrap the revision-aware codec once with `EncryptingObjectSerializer<T>`
using the same encryptor. Resolve `IEncryptionKeyMigration<T>` under the database key
and follow the two-pass check above before initializing the repository.

### Local and remote repositories

The managed repository implements `IManagedKeyMigration`. Run each call on the appropriate
installation. The central maintenance process normally handles the remote pass. A returning
device handles its own cache. You can also run both on one authorized maintenance device.
Insert the applicable calls **before** `notes.InitializeAsync` in the managed example.

```csharp
var remote = await notes.MigrateKeysAsync(
    RepositoryKeyMigrationTarget.RemoteStore, previousRemoteKeys, cancellationToken);
var local = await notes.MigrateKeysAsync(
    RepositoryKeyMigrationTarget.LocalCache, previousDeviceKeys, cancellationToken);
```

The remote pass uses the server's current version and does not depend on the local
version receipt. The cache pass uses the last activated generation, even if the server
has advanced. Keep that older model installed. The next normal initialization performs
any separate contract upgrade. A missing or invalid activation receipt blocks the local
pass. The cache also checks the synchronization metadata of every record against the
approved account, dataset and version before rewriting anything. A prior shared key
alone cannot transfer a cache between users. A live repository must be closed first.
A cache pass can run offline only when the normal signed setup, account checks and
keys allow it.

### Later rotations

Provision a new key under a **new ID** in the same ring. Ensure all authorized readers
can resolve it, then make it active. Keep the old IDs readable. Repeat the same operations
without passing `previousKeys`. Ordinary reads continue to accept scoped historical keys.
The scoped adapter uses `ReadHistoricalOnly`. Reading a record does not rotate its key.
Use `MigrateKeysAsync` for a complete pass. Existing applications that configure
`ReencryptOnRead` on their own AES encryptor retain that behavior until they opt in.
The maintenance pass rewrites fields as well as envelopes, including records an application
has never queried. It reports the number of live records scanned, rewritten and unchanged.

Each copy commits separately. Retain older keys until **every** required device,
backup, retained version, older contract generation and recovery copy has been accounted
for. A successful live pass does not certify that old keys can be deleted. See the
[OWASP guidance on key rotation and backups](https://cheatsheetseries.owasp.org/cheatsheets/Cryptographic_Storage_Cheat_Sheet.html#key-lifetimes-and-rotation).

## Recovery and verification

- A preflight pass checks payload authentication, field metadata, sizes, logical keys,
  contract versions and remote clock coverage before publishing replacements. The default
  MessagePack path edits the field map while preserving unrelated bytes. Other codecs
  must round-trip the original bytes when the edits are reversed.
- For direct maintenance, you can additionally supply `EncryptionKeyMigrationChecks`.
  Use `ValidateAccessAsync` to stop on a change in application permissions and
  `ValidateMetadata` to check application-specific ownership from authenticated
  extension data. Throw on denial. These checks cannot grant additional access.
  Keep them independent of the repository being migrated because it holds the lease.
- The built-in adapters check the current stored bytes, write one record at a time and
  read it back under the scoped key. They preserve storage keys, business revisions,
  extension metadata, unsent changes, version receipts and synchronization cursors.
  Maintenance uses physical writes. Change feeds and subscribers may receive refresh
  hints. The operation issues no application-level save and reserves no new revision.
- For File, finish any incomplete layout or contract conversion first. Active files must
  be in the active version directory. A loose, nested or earlier live record stops the
  pass. Retained history remains untouched. SegmentCore and Atlas operate on the active
  store. Existing local rollback anchors remain in force.
- The remote pass holds an exclusive authorized session within the normal record, byte
  and transport limits. Plan a maintenance window. The local pass keeps keys and record
  fingerprints in memory. Allow enough space for new ciphertext and log growth.
- Cancellation, an unavailable key, lost authorization or an interrupted connection can
  leave a mix of old and new records. Keep the dataset closed to ordinary writers. Restore
  authorized access to both key sets, inspect the durable outcome, then rerun the operation
  on a fresh repository. It authenticates existing replacements and skips current records.
  An uncertain commit must be reconciled before retrying. A failed rollback witness update
  requires [separate recovery](security-maintenance.md#recovery) first.
- A trusted `TcpStoreVersion` callback can use `RepositoryKeyScope.ForStoredRecord<T>`
  with the physical key, manifest and alias. Resolve that scope through an authorized
  operator provider. Use `scope.CreateEncryptor(ring)` with
  `scope.RecordContext(contract, recordKey)` and the returned logical record key. Authenticate
  all input, retain field binding and validate the output. The helper rejects unpartitioned
  keys and the repository clock. It grants no permission and never distributes keys.
- This protects record contents at rest. Keys used as filenames, record sizes, timestamps,
  routing identifiers, setup receipts and cursors may remain visible. Protect the device,
  the application's key service and its filesystem separately. A disconnected device
  cannot learn of membership revocation immediately. See [security boundaries](security.md#encryption-boundary).
