# TLS TCP transport and hosting

The optional MIT transport provides an opaque encoded-store client, a TLS TCP listener and a durable
SegmentCore adapter. The runnable [host sample](../samples/InterfaceDB.TcpStore.Host/Program.cs)
hosts the listener and database engine in one process. The database files live in a configured
persistent directory on that host.

In [preview.23](preview23-release-notes.md) a typed repository can reuse an admitted TLS connection. Only the transport is reusable after release. Configure [connection login](native-account-authentication.md#optional-login-per-tls-connection), [server search](tcp-repository.md#server-side-search) and [index checkpoints](local-search-indexes.md#tcp-host) independently. An opaque store has no implicit search schema.

For a device or third-party app that should receive only permitted fields, configure
[TCP record access](tcp-record-access.md) on both ends. The host then loads the authoritative
record in the caller's partition, checks revisions and rules, and serializes storage envelopes
locally. The following diagram shows the original opaque protocol for trusted clients.

```text
Trusted application / service
  -> envelope serialization
  -> TcpEncodedEnvelopeStore
  -> TLS over TCP + JWT access token
  -> TcpStoreHost: authentication + alias/operation permission + data policy + compatibility
  -> optional typed ownership validation before writes
  -> SegmentCoreEncodedEnvelopeStore
  -> SegmentCore files on a persistent volume
```

The public connector accesses one remote database without a persistent client database.
`IEncodedEnvelopeStore` defines storage operations, TCP control messages use MessagePack, and
envelope payloads use the configured object serializer. See [typed repositories](tcp-repository.md).
The transport and authentication packages first shipped in [preview.11](preview11-release-notes.md).
See [preview.23 installation and deployment](preview23-release-notes.md).

## Design decisions

| Decision | Reason and deferred work |
| --- | --- |
| Shared opaque storage operations | Keeps domain serialization at the trusted application and storage independent of the wire protocol. The typed repository now uses this seam; domain RPC remains separate application work. |
| Bounded storage leases | Unrestricted stores retain one session per alias. Policy-partitioned stores lease independently per authorized user/tenant/group scope, while serializing physical operations. The typed wrapper opens a short session per operation; subscriptions hold no storage lease. |
| Atomic mutation batches | Gives one-store atomicity without leaving a transaction open across network round trips or client disconnects. |
| Explicit unknown mutation outcome | A missing acknowledgement can follow a successful commit. Callers reconcile durable state; blind transport retries could repeat effects. |
| Bounded current-state pages | Supports restart reads with explicit memory/response ceilings. A separate current-state delta API uses bounded durable sequence cursors; expired cursors require a fresh snapshot. |
| TLS TCP with required JWT access tokens | The selected deployment path validates configured issuers and authorizes the store alias and capabilities. Explicit mutual TLS modes remain available for compatibility or an additional certificate requirement. |

## Scope and ownership

Implemented operations are get, put, delete, get-many, atomic mutation batch, bounded enumeration,
checkpoint and ping. The host opens only configured stores, and a connection selects an alias;
client messages cannot name host filesystem paths. The default SegmentCore setup uses
durable participant commits with write-through logs. A host can select a different
[durable transaction protocol](#choosing-the-segmentcore-transaction-protocol) when
creating a store. Mutation success follows completion of the underlying operation.

The host grants **one active storage session per alias** for non-isolated stores, and one per validated
data scope for policy-partitioned stores. A competing session for the same lease receives `Busy`.
Every storage lease stops admitting operations at its maximum lifetime (five minutes by default),
which ping cannot extend.
Client requests are serialized within a session. One process must own a physical
store directory; different aliases must not bypass that ownership. Multiple independent aliases
can be hosted by the library, while the sample deliberately configures one store.

`EncodedEnvelopeSerializer<TContract>` reuses InterfaceDB's existing object serializer and checks
that the physical key matches the envelope key. Its caller supplies the prepared envelope and
stable authenticated encryption associated data. An unversioned opaque host does not need the domain contract DLL merely to save or retrieve these bytes. A host using `ContractDataAccessPolicy<T>` deploys the contract, allowed implementations and configured serializer to validate ownership fields before writes. A versioned host also deploys trusted validation/migration code and its dependencies; clients never supply executable migration code.

The [typed repository](tcp-repository.md) connects this seam to `IRepository<TContract>`.
Each operation takes a short exclusive session and preserves strict revisions. Exact ID reads
fetch one record. Keyed operations can refresh key metadata under the lease. General queries
load a bounded snapshot. An injected `IDataAccessPolicy` resolves the server-owned data partition. Disposable change hints
and current-state deltas are available. The connector has no persistent client database or offline
write queue. It does not implement distributed conflict resolution or general request deduplication.

For the opt-in typed handshake and matching host registration, see
[user, membership and shared repositories](repository-access.md). An attributed client requires
the host to confirm its declaration. A missing or different declaration fails before data access.

The preview.13 access-policy update replaced the old subject/shared modes with
`TcpStoreRegistration.AccessPolicy` and an optional host `DefaultAccessPolicy`. Configure subject,
claim-based tenant/group, interface-declared ownership, unrestricted or custom policies through DI. The server authorizes selectors and
returns an opaque scope identity; typed clients bind caches and subscriptions to it. The wire protocol
is version 3 and intentionally rejects old peers. See [data policies and upgrade steps](data-access-policies.md).
Register independent stores for independent aliases; restart the host to change registrations.

## Choosing the SegmentCore transaction protocol

Leave `transactionProtocol` unset for existing participant stores. For a new application
store you may choose `MutationWriteAheadLog`. In the sample host set the top-level
JSON property `"transactionProtocol": "MutationWriteAheadLog"`. This selects the
data store protocol, including versioned generations. The sample's local account
store is configured separately. Applications hosting the adapter directly can use
the same setting on `SegmentCoreEncodedEnvelopeStore.OpenAsync` or `VersionedTcpStore.OpenAsync`.

```csharp
using Idb.Storage.SegmentCore;
using Idb.Transport;

await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(
    dataDirectory, transactionProtocol: SegmentCoreTransactionProtocol.MutationWriteAheadLog);
```

- `ParticipantCommit` is the default. Participants make their prepared data durable
  before the coordinator commits.
- `MutationWriteAheadLog` writes a complete transaction to the coordinator log and
  flushes it before acknowledging the write. Recovery can reconstruct missing derived
  records. A checkpoint flushes the derived logs before advancing the recovery point.
  Budget disk space for the additional copy of recent payloads and test reopen time.
  Schedule checkpoints and monitor journal size. See [SegmentCore transactions](segment-core-transactions.md)
  for recycling thresholds and the recovery contract.

The protocol is a permanent choice for a given store. Reopen each generation with the
same protocol. A mismatch fails closed. Changing this setting does not convert an
existing database. Keep the protocol choice with backups and restore procedures.
Test storage behavior and recovery on the deployment hardware before rollout.

## Typed search over TCP

For search the repository negotiates `idb-lease/5`, `idb-lease/4`, `idb-lease/3` or `idb-lease/2` over TLS.
This adds one optional command within the existing version-3 transport. A version-1 lease
or a non-negotiating peer keeps the original commands. Only an authenticated application
alias configured with `WithServerSearch` advertises support in the lease acknowledgement.
Search works with a single-use connection too. An ordinary encoded connection cannot
request it. See [server-side search](tcp-repository.md#server-side-search) for registration.

Versions 3 and 4 of the **lease protocol** permit a feature field in the operation hello
and successful reply. It negotiates search, keyed reads and [connection login](native-account-authentication.md#optional-login-per-tls-connection)
separately. Older agreements keep the previous frame shape. A typed operation may release
its storage lease while keeping TLS open. The client telemetry event `TcpClient.Disconnect`
measures that release exchange. It does not count physical socket closes.

The client translates a supported LINQ predicate to a bounded MessagePack filter with
fixed operations and typed scalar literals. No .NET expression tree, code, runtime type,
method name, serializer or permission travels in the filter. The server accepts a maximum
of 8 KiB, 31 nodes, depth 8 and 1,024 UTF-8 bytes per scalar string, subject to smaller
negotiated limits. It binds fields against its own interface and any approved record view.
The server-selected access scope also owns the search index. The three required capabilities
are `Read`, `Enumerate` and `GetMany`. The host checks individual permissions as well as
the combined grant before and after reading.

A successful response contains matching records and an optional continuation bound to the
current operation and lease. Plain envelope searches include the existing revision clock
on the first page when present. Projected endpoints return only public IDs, revisions and
approved values. A clean first-page decline permits client evaluation. Any error, missing
continuation or failed authorization ends the search. The client buffers and validates
matches before handing results to application code.

### Inline read sequence

When both sides opt in to [inline reads](tcp-repository.md#inline-reads-on-an-authenticated-connection),
lease version 4 or 5 permits a read in an operation hello on an already authenticated
`Provider` socket. This is independent of the transport frame version, which stays at 3.
The ordinary lease, contract, capacity and operation checks apply. The first login,
discovery, record changes and subscription commands use the original sequence.

1. The client sends hello 1 with its requested limits, scope, bounded read and timeout.
   The only supported commands are a clock-and-ID `GetMany` and the first page of a
   search. The host must have granted the feature on the previous lease and grant
   it again now. A changed account, authority or agreement cannot reuse that grant.
2. The host replies with the ordinary admission result 1 and read result 2. For a
   successful terminal read the server checks post-read authorization and takes
   ownership of the complete encoded response before releasing the storage lock.
   A continuation, clean decline or recoverable size rejection keeps the ordinary
   lease. The client sends subsequent commands and releases it explicitly.
3. For a terminal read the server sends release confirmation 3 without another client
   request. These are separate ordered frames. A client may reuse the socket only
   after checking the receipt. It deducts elapsed time since the request from the
   advertised idle interval. Uncertain or expired sockets are discarded.

For an attached read the request bytes travel with the hello. The client read or query
event therefore reports zero additional bytes sent. The disconnect measurement covers
consuming the release confirmation. Use end-to-end elapsed time and actual network
bytes to compare these calls with the ordinary three exchanges.

### Optional version 5 lease features

The transport frame remains version 3. Peers negotiate `idb-lease/5` through TLS
before using the extensions. The client offers earlier lease versions too. An older
peer receives no new feature bit or extra response payload. Existing settings keep
their defaults.

- With [discovery login](native-account-authentication.md#optional-login-per-tls-connection),
  a typed password client can offer version 5 on its initial discovery socket.
  Discovery still sends an ordinary request. An accepting host returns the
  connection login flag and release acknowledgement 2. The first typed hello
  must match the account, alias, storage access identifier, requested scope and
  approved boundary. The host checks the manifest and permissions, then binds
  the operation kind and capability set. The original lifetime remains in force.
- With [batch commit cursors](tcp-repository.md#optional-keyed-read-and-batch-optimizations),
  the host must agree to keyed reads and the commit cursor flag. Only a store
  that commits the exact opaque bytes together with its change journal can opt in.
  The host checks enumeration rights before and after the commit. An eligible
  batch can include a payload in the acknowledgement with format byte 1, two
  one-byte UTF-8 lengths and the two opaque positions in order. Each length is
  1 to 100 bytes and must also fit the negotiated key limit. Missing metadata
  leaves the client on the previous change position. The client checks response
  shape and affected count. A malformed acknowledgement means an uncertain write.
  A position conveys no permission and cannot authenticate another request.

### Short waits for a busy scope

With connection login enabled, a host may set `TcpStoreHostOptions.MaximumInlineReadWait`
to a short duration, for example `TimeSpan.FromMilliseconds(25)`. In the sample
host use `"allowConnectionLogin": true` and `"maximumInlineReadWait": "00:00:00.025"`.
The default is zero, which preserves immediate `Busy`. Positive durations must be
1 to 1,000 ms and shorter than both the handshake and operation limits.

Only a valid inline read on a previously authenticated connection can wait. A
concurrent read may finish before the budget runs out, avoiding disconnection and
a fresh password check. The waiter occupies a connection slot, owns no storage
lease while waiting and can only proceed after acquiring its own exclusive lease.
The server revalidates the login, account, access policy and scope after waiting.
The wait consumes operation time. A timeout or a lost race for the partition can
still return `Busy` before dispatch. The repository admission policy controls
retries. A dispatched operation is never replayed by this feature.

Monitor `TcpStoreHost.WaitingInlineReads` alongside rejected admissions, connection
count and end-to-end latency. This is an instantaneous count across aliases.
There is no ordering guarantee for competing waiters. Start with the default,
measure contention and check available connection slots before enabling a wait.
Ordinary admission, writes, subscriptions, JWT and initial logins are unchanged.

## Authentication

Select `Provider` mode for
[native username/password accounts](native-account-authentication.md). TLS, alias permission and
data policies remain required. New mode/message values extend the version-3 frame without
changing existing JWT frames; old peers reject Provider mode. In this mode only, the handshake's
credential slot carries bounded provider credentials and the successful reply carries a non-secret
account-identity receipt. Account registration uses a separate bounded first-message operation;
it cannot address the credential store as an application alias. Use matching new client/host builds.

The selected deployment uses `AuthenticationMode = JwtBearer`. **Every storage session requires a
valid access token**. A configured client obtains its token before each new storage lease, including on a reused TCP connection.
A supplied token is also supported. Missing/invalid tokens never receive storage access. The host
has no anonymous fallback and the client cannot negotiate a weaker authentication mode.

TLS is required in every mode, including JWT. `JwtBearer` does not require a client certificate;
`MutualTlsAndJwtBearer` requires both. The original `MutualTls` API default remains for existing
callers, so new deployments must explicitly configure `JwtBearer` on both sides. Do not expose an
additional certificate-only endpoint if the deployment requires tokens for all access.

The [JWT authentication guide](jwt-authentication.md) describes trusted issuers, Keycloak settings,
client token providers, scopes, expiration and bounded signing-key refresh. Browser login and
domain-specific authorization are outside the raw storage transport.

## Run the host sample

The sample requires the .NET 10 SDK. Build from this public repository; no other checkout is needed:

```powershell
dotnet publish samples/InterfaceDB.TcpStore.Host/InterfaceDB.TcpStore.Host.csproj -c Release -o artifacts/tcp-host-publish
```

Copy `samples/InterfaceDB.TcpStore.Host/hostsettings.jwt.example.json` to a deployment-owned
`hostsettings.json`, outside source control. Supply:

1. The persistent data directory and configured store alias.
2. A server PFX containing its private key and server-authentication EKU. Its DNS names must match
   the client `Host` or `TargetHost`.
3. The environment variable holding the PFX password. The JSON file contains only that variable's
   name, never the password.
4. `authenticationMode: "JwtBearer"`, exact trusted HTTPS issuer/discovery/JWKS addresses, the
   storage audience, accepted algorithms/types and required scopes. The example uses Keycloak's
   default JWT header plus the `typ: Bearer` payload discriminator. Client certificate pins may
   be empty in this mode. See the [configuration guide](jwt-authentication.md#host-configuration).
5. The deployment's compatibility manifest, also provided to clients. Replace every sample
   identity/hash with the values established by the application build and storage configuration.

All relative paths resolve against the JSON configuration file's directory. Replace example
identity-provider addresses and manifest values with the deployment's actual settings.
The default listener is `127.0.0.1:7443`. Select a private interface address, or `0.0.0.0` when a
container's network must reach the process.

Have the process manager or secret store supply `IDB_SERVER_PFX_PASSWORD` (or the configured name),
then run:

```powershell
dotnet artifacts/tcp-host-publish/InterfaceDB.TcpStore.Host.dll /deployment/hostsettings.json
```

For an interactive development console, append `--console` and enter `stop` to perform graceful
shutdown. Standard service mode does not read stdin. The sample uses temporary Windows key
containers (`DefaultKeySet`) for Schannel compatibility, and ephemeral keys on other platforms;
the service identity needs permission to create its temporary key container. No certificate is
installed into a trust store.

### Optional contract descriptions

Publish a schema per store alias by setting `TcpStoreRegistration.ContractDescriptorProvider`.
The host calls the provider at startup with the alias and active manifest. A provider can
return a Protobuf schema, JSON Schema, or other UTF-8 contract text. Returning null leaves
schema discovery disabled for that alias. The descriptor's identity, version and schema
hash must match the active manifest. Supply the schema for the deployed contract as an
explicit artifact. Its schema hash is the compatibility identifier from that manifest.

The sample host accepts a `contractDescription` object in its settings file. For example,
if the existing manifest declares `GroupMessage`, version `1.0.0`, and hash
`group-message-v1`, its settings can include:

```json
{
  "contractDescription": {
    "contractIdentity": "GroupMessage",
    "contractVersion": "1.0.0",
    "contractSchemaHash": "group-message-v1",
    "mediaType": "text/x-protobuf",
    "schema": "syntax = \"proto3\"; message GroupMessage { string text = 1; }"
  }
}
```

Omit `contractDescription` to leave schema discovery disabled. The CLI can print the
active manifest and descriptor as JSON:

```powershell
dotnet run --project samples/InterfaceDB.TcpStore.Client -- clientsettings.json --describe-contract
```

Application clients can use `TcpEncodedEnvelopeStore.DescribeContractAsync(options)`
with their usual TLS, authentication, alias, and scope settings. Discovery requires
read permission on the requested store and applies the host's data access policy.
The server checks contract identity and returns the schema for the active version,
even if the caller supplied an older version for that contract. The encoded descriptor
is limited to 64 KiB and must also fit the negotiated payload and frame limits.

The TCP request uses the existing handshake shape with message kind 11. The
`HelloResult` carries the manifest and a found response whose binary payload is the
UTF-8 JSON descriptor. Compatibility discovery and established storage sessions keep
their existing message shapes. An updated host returns `UnsupportedCapability` for
a store without a descriptor. An older host can close the connection when it receives
the new request.

Only the explicitly registered schema and compatibility metadata are returned.
The host serves the prepared descriptor without opening a storage session or invoking
a record serializer. The descriptor provider can also be used by a future gRPC host.
Standard gRPC reflection would describe that host's registered RPC services and messages.

### Explicit mutual TLS compatibility mode

`hostsettings.example.json` retains the original certificate-only configuration. That mode requires
at least one client certificate fingerprint: SHA-256 of the complete DER certificate, exactly
64 hexadecimal characters without separators. The placeholder pin is deliberately invalid. This
mode is available to existing integrations; it is not the selected token-required deployment path.

In either certificate-requiring mode the sample requires exact client certificate pins, current certificate validity and an explicit
client-authentication EKU. Its trust callback intentionally uses those configured pins instead of
the platform CA chain decision. Possession of the corresponding private key is proven by mutual TLS.
Every pinned client is authorized for the sample's one alias; pins do not express application users
or tenant permissions. Pin removal and certificate rotation require a host restart, which also ends
existing sessions. This pin policy does not consult CA revocation lists. Keep client private keys
in trusted service credentials and manage pin revocation operationally.

For a CA-managed host, use `TcpStoreHost` directly with the platform certificate validation default
or an explicit private-CA policy, and supply an `AuthorizeClient` function mapping the verified
certificate identity to allowed aliases. Certificate-requiring modes require both a client certificate
and that authorization decision. An unconditional certificate validation callback is unsafe.

The sample stops the listener and awaits active storage work before disposing the store on Ctrl+C,
SIGTERM or normal process exit. Shutdown closes connections, so a client with an in-flight write may
need outcome reconciliation. Configure the service manager's shutdown grace period for the longest
expected commit/recovery work. SIGKILL and machine loss bypass graceful cleanup and rely on store
recovery; the sample adds no new physical power-loss qualification.

## Client usage

The client validates the server's CA chain and hostname by default. A private CA must be trusted
by the client platform, or an explicit equally strict validation policy must be supplied. Both
endpoints require TLS 1.2 or TLS 1.3.

```csharp
using Idb.Authentication;
using Idb.Transport;

// `manifest` is the exact CompatibilityManifest used by the configured host alias.
// `encodedEnvelope` was produced by the application's existing envelope serializer.
using var tokenProvider = new ClientCredentialsAccessTokenProvider(new()
{
    Authority = "https://identity.example.com/realms/interfacedb",
    ClientId = "storage-service",
    ClientSecretEnvironmentVariable = "IDB_OIDC_CLIENT_SECRET",
    Scope = "interfacedb.storage"
});

await using var remote = await TcpEncodedEnvelopeStore.ConnectAsync(new()
{
    Host = "storage.internal.example",
    Port = 7443,
    StoreAlias = "catalogue",
    Manifest = manifest,
    AuthenticationMode = TcpStoreAuthenticationMode.JwtBearer,
    TokenProvider = tokenProvider
});

await remote.PutAsync(physicalKey, encodedEnvelope);
byte[]? stored = await remote.GetAsync(physicalKey);

await remote.ApplyBatchAsync([
    new EncodedMutation("key-a", encodedEnvelopeA),
    new EncodedMutation("key-b", encodedEnvelopeB),
    new EncodedMutation("deleted-key", null)
]);

string? after = null;
do
{
    var page = await remote.EnumerateAsync(pageSize: 64, afterKey: after);
    foreach (var record in page.Records!)
        ProcessEncodedRecord(record.Key, record.Payload);
    after = page.NextAfterKey;
} while (after is not null);
```

A null mutation payload means delete. An empty byte array is a valid value. Batch mutations must
use distinct keys and commit atomically within the one registered SegmentCore store. There is no
transaction spanning aliases or external systems, and no remotely held begin/commit transaction.

## Failure and retry contract

If a mutation may have reached storage but its outcome cannot be proven, the client throws
`RemoteCommitOutcomeUnknownException`. This includes a lost acknowledgement, disconnection or
deadline/cancellation after dispatch. **A timeout does not prove rollback.** Open a fresh session
and reconcile the affected keys or the application's durable operation state before deciding
whether to retry. The transport never retries a mutation automatically and does not persist
request IDs for deduplication. A request's correlation ID only orders messages within its session.

A failed session must be replaced explicitly. Compatibility, authorization, capability, busy and
resource-limit errors use `RemoteErrorCode`. Remote error messages do not expose host exception
text or paths. `OnError` is host-local diagnostics; the sample logs exception type only for
connection errors.

JWT expiration ends the authorization for that lease. Direct encoded-store callers must open
a new session with a valid token. The typed client asks its provider for a token for each
new lease, including on an idle TLS connection. An already
started mutation retains its commit/outcome rules even if the token expires while it is running.
Expired or disconnected sessions never trigger automatic mutation replay.

Cancellation uses bounded operation deadlines and connection closure. Storage may finish after
the transport deadline if it has crossed a durable commit boundary. The host keeps the alias leased
until that work completes, preventing a replacement session from overlapping the previous writer.

## Protocol and resource bounds

Every TLS stream starts with a MessagePack hello identifying the authentication mode, access token
when required, alias, compatibility manifest, required capabilities and client resource limits.
The host authenticates and authorizes the session and verifies the complete manifest before
admitting payload operations and chooses the lower client/server limits. Manifest equality checks
compatibility only; a caller's claimed schema/build hash does not prove what code it is executing.

Preview.23 uses transport frame version 3 and rejects frames with versions 1 and 2.
The [protected record protocol](tcp-record-access.md) has a separate version. Preview.23
uses protected record v2, so a preview.22 protected client needs an upgrade even though
both versions use the same frame format. Upgrade protected clients and hosts together.

A frame has a 44-byte header followed by one MessagePack value.

| Bytes | Meaning |
| --- | --- |
| 0–3 | ASCII `IDBT` |
| 4 | Wire version, currently `3` |
| 5–7 | Reserved, must be zero |
| 8–11 | Unsigned big-endian MessagePack body length |
| 12–43 | SHA-256 of the body |

The checksum detects damaged frames; TLS provides authentication and confidentiality. The body
uses explicit fixed-length arrays for its message, manifest, limits, request and response shapes.
The base array has 14 fields covering kind, correlation ID, alias, manifest, limits, capabilities,
request, response, error, timeout milliseconds, authentication data, authentication mode,
requested scope and scope identity. A declared access ID adds field 15. On a negotiated
`idb-lease/3`, `idb-lease/4` or `idb-lease/5` operation hello or successful reply, a nonzero feature mask adds field 16
and field 15 can be null. The feature bits are search (1), keyed reads (2), connection
login (4) and batch commit cursors (8, version 5 only). The client checks that the reply only enables requested features.

The authentication field carries credentials on admission. The host never echoes a credential.
In Provider mode, a successful reply uses that field for a non-secret account receipt.
The receipt cannot authorize another connection. An agreed continuation omits credentials
and requires the existing login on that same TLS socket. The requested scope is an untrusted
selector. The server's scope identity is an opaque approved boundary.
The authentication field ceiling is 16 KiB and also counts toward
the frame limit. The frame decoder never deserializes domain objects. An optional typed write policy
decodes envelopes separately using the configured serializer and runtime allowlist. The decoder rejects
unknown message/command values, unexpected fields, malformed/truncated frames, trailing data,
bad sequence IDs and oversized lengths before unbounded allocation. The operation and shape
definitions live in `EncodedStoreContracts.cs`, `TransportContracts.cs` and `MessagePackFrameCodec.cs`.

| Default limit | Value |
| --- | --- |
| Pre-authentication hello including header | 64 KiB |
| Authenticated complete frame including header | 8 MiB |
| One encoded payload | 4 MiB |
| UTF-8 key | 1,024 bytes |
| Batch keys/mutations | 64 |
| Requested page records | 128 |
| Host connections including handshakes | 16 |
| Idle typed connections | Up to 7 by default, counted in the 16. Set `MaximumIdleConnections` to zero to disable. |
| Active storage sessions | 1 per unrestricted alias, or 1 per resolved policy scope |
| Long-lived subscriptions | Half of MaximumConnections (8 by default); configurable with MaximumSubscriptions |
| Handshake/connect timeout | 15 seconds |
| Client operation / host maximum operation | 30 seconds |
| Storage session idle timeout | 2 minutes |
| Storage session admission lifetime | 5 minutes; configurable up to 10 minutes |
| Subscription lifetime | Until disposal, connection failure, JWT expiry or authorization failure; no storage polling |
| SegmentCore total record capacity | 100,000 by default; enforced before commit |
| SegmentCore partition capacity | 10,000 by default; cannot exceed total capacity |
| Requested data selector | 1,024 UTF-8 bytes |
| Lazy partition index | 10,000 retained keys, 16 partitions, 8 MiB estimated metadata per store |
| Oversized partition traversal | Up to 4 MiB estimated key metadata per active lease, also capped by the store's estimated byte limit |

When a scoped key list exceeds the retained key count, the built-in SegmentCore selector can keep
the ordered keys for consecutive pages in the current lease. Set
`PartitionIndexOptions.MaximumTraversalBytes` to zero to disable this extra scratch space.
A changed cursor, a different command, cancellation or the last page ends the walk. Committing a
mutation invalidates earlier walks. A disabled index or a list outside the scratch budget uses ordinary
page selection. The walk contains no record data or credentials. Each page still requires approval
and must fit the key, record and response limits.

Aggregate batches must also fit the frame budget; 64 individually legal payloads are not necessarily
one legal batch. Enumeration limits response bytes as well as record count. Get-many can fail when
the aggregate response exceeds its budget. A client negotiating lower limits may receive
`LimitExceeded` when existing records cannot fit its response frames.

New writes are checked against the configured payload/frame limits before storage. Network and
control-message allocations are bounded by the negotiated limits. For a pre-existing store,
SegmentCore's public read API allocates a stored value before the adapter can inspect its size;
an oversized legacy record can therefore allocate up to the engine's 256 MiB complete-record ceiling
before `LimitExceeded` is returned. Qualify existing data as trusted and within the configured limits.
The transport payload cap is not a pre-read disk-allocation ceiling.

Enumeration is ordinal keyset paging of current state. Policy partitions use a bounded lazy key
index by default; first access, eviction and oversized partitions require a scan. Unrestricted
enumeration and disabled indexing retain snapshot/sort selection. See [partition selection and
diagnostics](data-access-policies.md#bounded-partition-selection) for DI, budgets and measured costs.
New keys are admitted only while the configured total and authorized-partition capacities remain
available; overwrites and capacity-releasing deletes remain possible at the boundary. Partition
enumeration applies its ceiling after filtering to that authenticated partition. Pages do not form a durable
snapshot or change feed; writes between pages can affect the result. The separate `ReadDeltaAsync` API uses durable current-state cursors. Larger datasets still require additional paging/query and capacity qualification before raising these bounds. The [typed wrapper](tcp-repository.md#reusing-a-connection) releases the lease between calls and waits without a ping. Direct encoded-store clients holding an idle lease should close it
or send an explicit ping before the idle timeout; ping does not extend the session admission lifetime.
An operation is cancelled at that boundary. Its lease remains held until invoked storage settles, so
an uncertain mutation is never overlapped by a replacement writer; deployed store implementations
must honor cancellation and the built-in SegmentCore adapter does so.
Subscription connections use OS TCP keepalive
(30 seconds idle, 10-second intervals, 3 failed probes) and wait for push frames.

## Cloud deployment choices

The database service is a long-running process with a TCP listener, server certificate and durable
storage. The port can remain private between trusted services. A public domain gateway can provide
ordinary HTTPS to mobile/web applications and call this private database service after enforcing
the application's user, family, tenant and operation permissions.

| Deployment | Infrastructure consequence |
| --- | --- |
| One VM/service | Run the published host under a process manager, mount durable storage and permit the configured TCP port from trusted clients. |
| Container on a VM or orchestrator | Mount persistent data and certificate/config secrets, bind the container interface, and expose a TCP service. The writable container layer is not the database volume. |
| TCP load balancer | Pass encrypted TCP through to the owning host, preserving end-to-end TLS and any required client certificate. |
| HTTP-only hosting/ingress | This raw TCP listener cannot run behind a route that accepts only HTTP. Choose TCP-capable hosting for this connector. |

For AWS Network Load Balancer, use a **TCP** listener for end-to-end mutual TLS; a TLS listener
terminates TLS at the load balancer. [AWS listener documentation](https://docs.aws.amazon.com/elasticloadbalancing/latest/network/load-balancer-listeners.html).
Azure Container Apps has explicit TCP ingress support and external TCP networking/port constraints;
verify those against the chosen environment and persistent-storage design.
[Azure ingress documentation](https://learn.microsoft.com/azure/container-apps/ingress?tabs=bash).
Kubernetes can expose a TCP service through `LoadBalancer`, subject to the cluster's provider.
[Kubernetes load balancer documentation](https://kubernetes.io/docs/tasks/access-application-cluster/create-external-load-balancer/).

Use one active host instance per physical store. Adding replicas behind a load balancer does not
replicate SegmentCore files or make several writable owners safe. Scale distinct stores using
explicit partition/alias routing; shared-store failover needs ownership/fencing and a separately
qualified storage plan. Rolling upgrades must stop the old owner before starting a replacement on
the same data directory. Do not enable automatic scale-out for this single-store sample.

For containers, publish for the target OS/runtime and copy only the publish output into a suitable
.NET 10 runtime image. Supply configuration, PFX files and persistent data as runtime mounts, with
the PFX password injected by the secret manager. No Docker build needs access to private keys, and
the image does not need the source repositories. The [local Docker sample](../samples/InterfaceDB.TcpStore.Host/docker/README.md)
uses a Dockerfile over prepared Linux publish output, a loopback-only TCP port, one nonroot storage
container and a persistent named data volume. Read-only runtime mounts supply the server certificate
and configuration; client/CA private keys stay outside the container. The preparation and Compose
commands in that guide are the starting point for local deployment.

Use process supervision and a listener-level probe for basic liveness. A TCP connect probe proves
only that the port accepts connections; it does not prove a durable commit. A full authenticated
ping needs a session and can receive `Busy` while the owning client is connected. Storage readiness,
backup/restore, disk-space alerts, certificate expiry and commit latency need operator monitoring.
For a simple consistent offline backup, stop the host and copy the closed store, then verify restore
in a separate directory. Do not assume copying changing live database files is a consistent backup.

This implementation supplies the transport and host foundation. A cloud deployment still needs
its own volume durability/latency qualification, restart recovery checks and failure-handling tests.
