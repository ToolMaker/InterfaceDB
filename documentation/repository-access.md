<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# User, membership and shared repositories

> **Preview.24.** See [the upgrade requirements](current-runtime.md) before using this guide with existing databases.

Available from [preview.20](preview20-release-notes.md). Use matching client and host builds. A stored interface
can describe which records belong together. The host authenticates the caller, checks permission
to use the store and resolves the permitted dataset **before sending records to a device**.

**With indexed TCP searches**, the host authorizes the caller and resolves the dataset before consulting a retained index. A user-scoped store can have a separate active index per user dataset. Members of a family can share their authorized partition's index only for a stable common view. Physical connection reuse, an index hit and a record ID grant no access by themselves. See [index lifetime](indexes.md) and [protected edits](tcp-record-access.md).

## Choose the boundary

| Declaration | What a signed-in account can receive | Example |
| --- | --- | --- |
| `[StorageAccess(StorageAccessMode.User)]` | Records for this authority and stable account ID | A user's private notes |
| `[StorageAccess(StorageAccessMode.Membership, "Family")]` | Records for one authorized Family value within the authority | A family calendar |
| `[StorageAccess(StorageAccessMode.Shared)]` | The same dataset as other authorized logins from this authority | An application catalogue |

A single app can use all three on different interfaces. Each server dataset has one policy.
Two accounts may use the same storage key in different partitions. A credential shared by all
devices represents **one account**. Use distinct authenticated accounts for individual data.

```csharp
using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;

[StorageAccess(StorageAccessMode.User)]
[StorageScope(VersionTag = "1.0.0")]
public interface INote : IStoredContract<INote>
{
    [SearchIndex] string Title { get; set; }
    string Body { get; set; }
}
```

Put the attribute on the stored interface or an inherited interface. Inherited declarations
must agree. No owner field, bearer token or username is added to stored objects.
The host never uses a caller-supplied account label to grant access.

## Register the trusted interface on the host

For an online repository, supply the deployment's manifest and encoded store.

```csharp
using Idb.Transport;

var notes = TcpStoreRegistration.ForContract<INote>("notes", manifest, store);
await using var host = await TcpStoreHost.StartAsync(hostOptions with { Stores = [notes] });
```

For a versioned store use `versionedStore.Registration.WithContract<INote>()`. In both cases
configure TLS, authentication and `AuthorizeIdentity` on the host. Use the latter to restrict
roles, aliases and operations. On the client, `TcpRepository<INote>` discovers the declaration
automatically and requires the server to confirm it. The raw encoded store has no .NET interface
to inspect. Always bind the server registration, even if every current client is typed.

For keyed DI, `services.AddStorageAccessPolicy<INote>("notes")` registers the same policy.
Assign `provider.GetRequiredKeyedService<IDataAccessPolicy>("notes")` to the store's
`AccessPolicy`. Keep one binding per interface and dataset. The typed helpers reject missing
or conflicting declarations and replacement of the policy. A raw client remains subject to the
host's policy on admission, each operation and each change notification.

For a managed local and remote repository, use a typed setup instead of the online registration.

```csharp
using Idb.Transport.Repositories;
using Idb.Commercial.Repositories;

var mobile = new ManagedClientSetup("mobile", "segment-core", RepositoryReadPreference.RemoteFirst,
    ManagedSetupProtocol.ClientManifest(manifest), "notes", "policy-1");
var registration = ManagedSetupRegistration.ForContract<INote>(mobile, store, CanUseNotes);
var registry = new ManagedSetupRegistry([registration],
    TcpManagedSetupAuthority.Audience(publicEndpoint),
    new RsaManagedSetupSigner(signingKey), offlineLease: TimeSpan.FromHours(8));
await using var host = await TcpStoreHost.StartAsync(registry.Configure(hostOptions with { Stores = [] }));
```

The application supplies `CanUseNotes` and the signing key. Additional host authorization
still applies. The host selects the client provider, read preference and contract version.
The [managed setup guide](server-managed-setups.md) describes the required services and trust settings.

## Map a login once in the authentication provider

`Idb.Authentication.ISecurityIdentity` carries a stable `Authority`, a non-recycled `UserId`
and named sets of `Memberships`. Each provider validates credentials independently.
The built-in mappings keep login details out of storage code.

| Provider | User boundary | How to supply Family |
| --- | --- | --- |
| JWT | Validated issuer and subject | Map a trusted access-token claim in `JwtAuthorityOptions.MembershipMappings` |
| Native account | Configured authority and immutable database account ID | Map an administrator-provisioned claim in `LocalAccountOptions.MembershipMappings` |
| Custom provider | Authority and ID from the authenticated provider | Return trusted membership values directly |

For example, map the same logical name to different sources. Use claims controlled by the
issuer or an administrator. Never map a user-editable profile value to a permission.

```csharp
var jwt = authorityOptions with
{
    MembershipMappings = new Dictionary<string, string> { ["Family"] = "family_id" }
};
var native = localOptions with
{
    MembershipMappings = new Dictionary<string, string> { ["Family"] = "households" }
};
```

Names and values are case-sensitive. A mapped name uses only its configured source.
If the source is absent, no similarly named value or chained mapping grants membership.
Use `RequestedScope` to select one value when the authenticated account belongs to several.
The host checks the selection. A managed profile can pin a value through `DataScope`.
A missing or ambiguous membership is denied. User and Shared reject selectors.

An `IAuthenticationProvider` can use its own directory without JWT fields. After verifying
the credentials and loading authorized groups from that directory, return an identity like this.

```csharp
using System.Security.Claims;
using Idb.Authentication;

var account = new SecurityIdentity(directoryAuthority, immutableAccountId,
    new Dictionary<string, IReadOnlyCollection<string>> { ["Family"] = allowedFamilyIds });
var principal = new ClaimsPrincipal(new ClaimsIdentity("directory"));
return new AuthenticatedIdentity(principal, sessionExpiry, "directory", account);
```

Supply principal roles if the host checks them. The provider must implement session
revalidation. The built-in identity snapshots the sets at sign-in. Changed grants take
effect on a new login or earlier session invalidation by the provider. The earlier
three-argument constructor still adapts authenticated principals with issuer and subject.
Certificate-only connections have no account identity for these declarations.

## What reaches the device

Use a fresh authority and repository for each login and selected dataset. The parent directory
and application label may be the same on a shared device with an attributed interface.

```csharp
var authority = new TcpManagedSetupAuthority(connection, "mobile", manifest.ContractIdentity,
    new RsaManagedSetupVerifier(trustedPublicKey), new FileManagedSetupReceiptStore(receiptPath));
await using var notes = LocalRemoteRepositoryFactory.CreateFromServer(
    authority, deployedNoteModels, installedNoteProviders, deviceCacheRoot, "notes", noteMapper);
await notes.InitializeAsync();
```

1. On first launch, the host signs the approved account, dataset, access declaration,
   setup, endpoint and expiry. The client verifies the approval before opening local storage.
2. The initial snapshot contains only records from that dataset. Later changes, deletion
   keys, batch operations and live notifications use that same scope. A full refresh after
   an expired cursor is still limited to the authorized dataset.
3. File, SegmentCore and Atlas use separate cache directories for each account and dataset.
   Version files, sync cursors, pending edits and migrations stay with their owner. Two members
   sharing a family on the server still have separate local caches.
4. Dispose the repository and subscriptions at logout. Create a new login session and
   repository before switching account or selected group. Earlier caches stay on disk for
   return visits and pending edits. Logout does not erase them.
5. A device used only by Alice never receives Bob's private notes. If Bob later signs in,
   his separate store can coexist on that device. A third account that never signed in
   has no private cache there.

Both LocalFirst and RemoteFirst keep their normal write and reconnect behavior. If an
account has pending changes, synchronization can resume only under the same approved identity.
Authentication denial, an incompatible declaration and an expired lease do not grant
offline access. A disconnected device cannot learn of a server-side revocation immediately.

- **Managed JWT.** A returning login can use its own unexpired signed setup and previously
  activated version while offline. Supply a trusted token provider bound to the active login.
  The local issuer/subject check detects account changes. Token validation happens on the server.
  Enforce the application's local unlock and logout policy before exposing cached data.
- **Managed native or custom provider.** Each fresh repository requires an online login.
  For offline use during that session, set `TcpStoreClientOptions.AccountSession` to an
  `IClientAccountSession` supplied by the trusted application. Return the current authenticated
  `AccountIdentity` and return null on logout. Without the guard the client requires an
  online account check. An expected ID by itself cannot log a user in.
- **Application-selected composition.** `LocalRemoteRepositoryFactory.CreateWithTcp` and
  `LocalRemoteRepositoryFactory.Create` select a version-independent cache partition for
  attributed contracts. Custom remotes must implement `IRepositoryCachePartition`, enforce
  the declared access model and recheck the active account. `CreateWithTcp` stores
  separate scope hints for returning JWT logins. It has no signed offline lease. Provide your
  own offline access guard. If you supply already-open local repositories or cursor stores,
  dedicate them to one account and dataset. A borrowed store cannot be relocated automatically.

## Upgrade and protection of existing data

- Unannotated contracts keep their existing policy registrations. Standalone embedded
  repositories have no login boundary. `[StorageAccess]` applies to authenticated remote
  access and the corresponding composition. Do not expose direct access to another cache.
- Coordinate the [client and server upgrade](current-runtime.md) for every remote
  contract. Typed clients require confirmation during discovery, connection and
  subscription. Unannotated connections use the same current frame layout.
- User retains the existing `SubjectDataAccessPolicy` partition. Membership retains
  `ClaimDataAccessPolicy` keys when the logical name, authority and value match. Renaming
  a logical claim changes that boundary. Explicit Shared uses its own authority-scoped
  partition. Legacy unrestricted records remain in the original unpartitioned dataset.
- Before adding the declaration to an existing installation, synchronize outstanding
  edits or arrange a controlled migration. The new account directories do not adopt,
  delete or repartition previous caches. Reapprove online. Changing a data scope or
  provider on an existing managed profile requires migration or a new setup name.
- For validated owner fields and per-batch checks, keep the existing
  [contract ownership policy](data-access-policies.md). Combining a repository
  declaration and `[StorageAccessClaim]` on the same contract is rejected.
- Access rules do not enable encryption. Protect the cache and receipts with application
  storage permissions. You can keep the [existing encryption options](security.md) or opt into
  [a key ring per approved dataset](scoped-encryption.md). Migrate existing encrypted records
  before opening them with the new settings.
  The directory digest is a routing identifier. It provides no confidentiality on its own.
