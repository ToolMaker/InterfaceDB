# TCP record access

Use record access when a trusted InterfaceDB host owns persistence and a client should receive only selected data. Use matching preview.21 packages on the host and clients. Both ends must opt in. Updating the package alone leaves the current protocol in place.

A profile editor is a good example. The device can change the display name, read the host's save count and never receive a private note. The app continues using `IRepository<T>` and the object's `Envelope` property. The client constructs its own envelope in memory. Only the record ID and revision represent the object's database state on the wire.

| Operation | What travels over authenticated TLS | What the host does |
| --- | --- | --- |
| Read | Record ID, committed revision and approved view | Select the authorized partition, load the stored record and project approved fields |
| Create | Proposed ID, expected revision zero and editable values | Require absence, validate the key, set trusted defaults and assign a revision |
| Update | ID, exact expected revision and editable values | Load the current record in that partition, check the revision and apply changes to a copy |
| Direct delete | ID and exact expected revision | Recheck the stored object and the delete permission |
| Synchronization | The same view plus a mutation ID and deletion flag | Keep a durable receipt for reconciliation. Return only the logical identity for a deleted item |
| Subscription | Change hint | Recheck authorization before delivery. The client refreshes authorized data |

A record ID is visible to the authorized client. Use opaque IDs if business keys are sensitive. An ID or revision grants no access. Session authentication, operation permissions and the server's data policy apply independently. Every authorized reader of a given partition can see every field selected for that alias. A query filter, a hidden control or a read-only property cannot enforce confidentiality.

## Configure a direct repository

The [runnable example](../samples/InterfaceDB.TcpRepository.Client/README.md) uses one profile per authenticated subject. Start with its [contract and projection](../samples/InterfaceDB.TcpRepository.Client/ExampleProfile.cs), [host write policy](../samples/InterfaceDB.TcpStore.Host/ProfileWritePolicy.cs) and [host registration](../samples/InterfaceDB.TcpStore.Host/Program.cs). Set `profileRecordAccess` to `true` in both example configurations. This switch belongs to the sample. Library applications use the registration methods below.

Define the readable and editable properties once in trusted application code. The factory must create a new detached object on every call. The scalar mapping is immutable, so keep the value returned by each call.

```csharp
ITcpRecordProjection<IExampleProfile> fields =
    new TcpRecordFields<IExampleProfile>("profile-v1", () => new ExampleProfile())
        .Editable(p => p.DisplayName)
        .ReadOnly(p => p.Counter);
```

`Editable` includes the property in the view and the edit. `ReadOnly` includes it only in the view. Leave private properties out of both. An edit supplies the entire editable set. A missing or extra field is rejected. Unselected properties on a client have their factory defaults, so queries and indexes should use visible fields only. The built-in projection accepts scalar properties with getters and setters, excludes the envelope and uses a fixed MessagePack field order. For nested data or multiple implementations, supply an explicit `ITcpRecordProjection<T>` with bounded decoding, approved concrete types and a versioned schema ID. Never deserialize arbitrary type names or bind a storage envelope from the network.

At the host's composition root, resolve the contract, projection, revision-aware serializer and `ITcpRecordWritePolicy<T>` from trusted services. In this example `store` is an open durable store, and `hostOptions` already supplies TLS, authentication, alias and operation authorization.

```csharp
var registration = new TcpStoreRegistration(
    "example-profiles", ExampleProfileConfig.RecordManifest, store)
{
    AccessPolicy = new SubjectDataAccessPolicy()
}.WithRecordAccess(new ExampleProfileConfig(), serializer, fields, writePolicy);

await using var host = await TcpStoreHost.StartAsync(
    hostOptions with { Stores = [registration] });
```

On the client, use the same base manifest, alias, contract version and projection. Supply the existing JWT or provider credentials and verify the server certificate. Register the repository within the signed-in account's lifetime.

```csharp
var options = new TcpRepositoryOptions<IExampleProfile>
{
    Connection = connection with
    {
        StoreAlias = "example-profiles",
        Manifest = ExampleProfileConfig.RecordManifest
    },
    Contract = new ExampleProfileConfig(),
    RuntimeTypes = new(typeof(ExampleProfile))
}.WithRecordAccess(fields);

services.AddTcpRepository(options);
```

Keep the return value of `SaveAsync`. It contains the authoritative view, including normalized values and server-managed fields. The input receives a new revision after success but may still contain the values the user typed.

## Enforce the business rules on the host

- Select an explicit data policy. A trusted `[StorageAccess]` declaration automatically binds user, membership or shared access. For a family, authorize the requested membership against the authenticated identity. With `[StorageAccessClaim]`, keep the matching `ContractDataAccessPolicy<T>` and ownership checks on all writes. See [data access policies](data-access-policies.md).
- Grant `Read` together with the required operation capabilities. This includes enumeration, multi-get, change lists and commits that return a record view. For a read-only typed repository use `Read | Enumerate | DurableCommits` and add `GetMany` if needed.
- Make `PrepareSave` validate the ID, allowed transitions, field lengths and values. Set ownership and privileged values from trusted state. Treat `current == null` as a new record. In sync mode this also applies to recreating a deleted record. Use `AllowDelete` for separate deletion rules. Both callbacks must be thread-safe and free of external side effects. A later item in a batch can still fail.
- The host checks the current revision, prepares the whole batch and runs the registered write policy before committing. A server reservation becomes durable with the records and clock in one atomic batch. Raw puts, raw deletes, raw batches, client-provided revisions for import and arbitrary extension metadata are unavailable on a record alias.
- A stale edit requires a fresh read and an application conflict decision. When a request may have committed but the reply is lost or permission changes, reconcile the outcome before retrying. A timeout does not prove rollback. See [typed repository behavior](tcp-repository.md).
- The ID, version check and scope protect against stale or unauthorized writes. They do not prevent an authorized user from deliberately submitting a permitted edit. Keep score calculation, purchases and other authoritative decisions in trusted code.

## Local and remote repositories

Use `WithSynchronizedRecordAccess` on both ends for the remote side of a composed repository. Direct mode intentionally excludes synchronization metadata. The two modes have distinct handshakes. A stable logical key links tombstones to local records even if the storage ID is different. The identity mapping must agree with `IResilientEntityMapper<T>`. Return an object with only that logical key from the deletion factory.

```csharp
var identity = new TcpRecordIdentity<INote>("note-id-v1",
    item => item.Id, id => new Note { Id = id });

var data = registration.WithSynchronizedRecordAccess(
    contract, serializer, fields, writePolicy, identity, serverKeys);
var setup = ManagedSetupRegistration.ForSynchronizedRecords(
    clientSetup, data, authorizeSetup);

var remote = tcpOptions.WithSynchronizedRecordAccess(fields, identity);
var model = ManagedRepositoryModel<INote>.FromTcp(remote)
    with { ScopedKeys = deviceKeys };
```

Here `registration` and `tcpOptions` are the original, unbound note registrations. Start the host registration and `clientSetup` with the same client-facing base manifest from `ManagedSetupProtocol.ClientManifest`. This excludes the host's private storage configuration. The example assumes a declared access scope for scoped key resolution. Without scoped keys, supply an explicit data policy or an access declaration. Supply the same bound registration to every setup for the alias. Use the signed registry and `LocalRemoteRepositoryFactory.CreateFromServer` as usual. The [integration tests](../tests/InterfaceDB.Transport.Repositories.Tests/SynchronizedRecordAccessTests.cs) show the full setup, offline replay and independent cache-key rotation.

Local-first writes can be pending while disconnected. Remote-first writes use the server's accepted view when online. A remote acknowledgement can arrive before the cache refresh. If the connection drops in that interval, the existing refresh guard can block stale offline access until reconciliation. Synchronization imports the host's accepted values, checks the mutation receipt after a lost acknowledgement and keeps the existing conflict rules.

Delete through the composed repository. A synchronized deletion requires delete and write permissions and the host policy's approval. A client may create and delete an item offline before its first upload. In that case the host validates the ID-only candidate as both an insert and a delete. No deleted contents, cache paths or pending-write queues travel in the receipt.

## Encryption and rollout

1. Decide who can open the stored data. Record access requires a trusted host with the contract, an allowlisted serializer and any storage keys. Keep opaque storage for applications that require client-only decryption. A field intentionally included in the view becomes readable to that client even if it is encrypted at rest. Do not add it to the view solely because its ciphertext is protected.
2. Configure encryption on the host. Use a contextual serializer or a plain serializer with a server-side scoped key resolver. Keep separate device keys for a managed encrypted cache. Set the resolver on the managed model as shown above, leaving the remote client options unencrypted. Key resolvers must authorize their own key access. Rotate device keys with `RepositoryKeyMigrationTarget.LocalCache`. Perform host key maintenance under trusted host control. The record protocol cannot rotate the server's keys or import an external revision.
3. Pause writes, reconcile pending offline edits and back up the authoritative store before changing an existing alias. Validate compatibility on a copy, including contract version, implementation allowlist, encryption context, serializer, revisions and any existing synchronization metadata. The feature does not convert stored formats or grant a host access to client-only keys. Keep an existing versioned store's base manifest and migration validation intact. Use separate storage for the example.
4. Update both ends together. The scalar projection fingerprints the selected names, types, order and edit permissions. Bump the declared version when changing custom encoding, semantics or the logical key mapping. Incompatible clients are refused. Never expose the same dataset through a second opaque listener or alias. Remove former access paths during the switch. Existing aliases keep the opaque protocol until explicitly changed.
5. Start with a fresh managed record cache. Server-configured caches use a separate directory and approved account/partition identity. Reconcile old pending edits before retiring an older cache. Check two users with the same record ID, stale saves, rejected batches, restart and reconnect. Avoid switching back to an old writer that cannot enforce the policy.

Use [an exact record read](tcp-repository.md#choosing-a-read) to fetch one approved view by its physical ID. The host verifies access and revision coverage. The client receives only the allowed fields and transport metadata. A fresh client can do this without enumerating the scope. The normal keyed API retains logical key grouping and collection limits. After initialization it refreshes key metadata from the change feed and fetches only the records needed for the operation.

Predicate queries and expression searches still load a bounded snapshot of authorized views into the client. The default collection limits are 10,000 records and 64 MiB. Record access adds neither protection against rollback of the entire storage volume nor access to historical records.
