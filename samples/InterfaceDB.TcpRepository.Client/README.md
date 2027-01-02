<!--
Copyright (c) 2026 Ernie Gunning.

Licensed under the MIT License.
See LICENSES/MIT.txt in the project root for license terms.

https://github.com/ToolMaker/InterfaceDB
-->

# Typed TCP repository sample

The [sample source](../../LICENSES/MIT.txt) is MIT. See the [licensing guide](../../documentation/licensing.md)
for the separate terms of the combined TCP package.

This .NET 10 console client uses `IRepository<IExampleProfile>` over TLS TCP. Supply the signed-in
user's access token through `IDB_USER_ACCESS_TOKEN`. The application's identity SDK owns login.

1. Build this project and `../InterfaceDB.TcpStore.Host` from this public source checkout.
2. Copy the sample JSON files to a new deployment directory. Configure a valid server certificate,
   Keycloak issuer/JWKS, database audience and scope. Keep `profileRecordAccess` enabled on both
   ends, subject isolation and the exact `ExampleProfileConfig.RecordManifest` on the host.
   Use the dedicated `profile-records` directory and an unused port.
3. Supply the PFX password through the host's configured environment variable and the access token
   through the client's variable. Never put credentials in committed JSON or process arguments.
4. Start the host with its config, then run the client commands in a separate terminal.

```powershell
dotnet run --project samples/InterfaceDB.TcpRepository.Client -c Release -- /deployment/clientsettings.json create Example
dotnet run --project samples/InterfaceDB.TcpRepository.Client -c Release -- /deployment/clientsettings.json read
dotnet run --project samples/InterfaceDB.TcpRepository.Client -c Release -- /deployment/clientsettings.json exact Example
dotnet run --project samples/InterfaceDB.TcpRepository.Client -c Release -- /deployment/clientsettings.json prefix Ex
dotnet run --project samples/InterfaceDB.TcpRepository.Client -c Release -- /deployment/clientsettings.json suffix ple
dotnet run --project samples/InterfaceDB.TcpRepository.Client -c Release -- /deployment/clientsettings.json rename Alice
dotnet run --project samples/InterfaceDB.TcpRepository.Client -c Release -- /deployment/clientsettings.json delete
```

The typed host example sets `profileServerSearch` to `true` for its authorized record view.
The three search commands return the first match in the signed-in account. This profile
declares an exact index on `DisplayName`, so prefix and suffix checks scan the visible name
values on the host. For a larger collection, see [enabling prefix and suffix indexes](../../documentation/tcp-repository.md#server-side-search).
Omit the flag for local expression evaluation. Both paths require a matching host build.

The sample keeps projected indexes temporary by default. To persist the approved
profile index locally, add the [optional host JSON section](../../documentation/local-search-indexes.md#configure-the-sample-host-from-json)
and supply a separate key through the host environment. Client settings stay unchanged.

There is one profile per principal. Two users can have separate records at the same key.
Create returns a counter of 1. Rename returns 2. Only the server increments that field.
The client receives the display name, counter, ID and revision. See
[TCP record access](../../documentation/tcp-record-access.md) for the trust boundary and upgrade steps.
The original `update` command changes the counter directly and is available only with the old
opaque configuration. Keep existing opaque stores separate from this example.
For multiple objects configure `ObjectCardinality.Multiple`, or supply an application
`IEnvelopeStorageIdentityFactory<TContract>`.

For a private CA set `serverCaCertificatePath`. Only for a development CA without revocation
infrastructure set `developmentCaWithoutRevocation: true`; hostname/EKU checks remain active.
Normal deployment uses platform trust/revocation.

Exit 0: success. Exit 2: revision conflict. Exit 3: unknown outcome requiring reconciliation.
Exit 1: other failure. Output is JSON without credentials. Optional update barrier files are
exclusively for the separate-process test.

See [integration and limits](../../documentation/tcp-repository.md). The independent-process
tests cover the [sample client](../../InterfaceDB.Transport.Tests/TcpRecordAccessTests.cs) and
[host restart](../../InterfaceDB.Transport.Tests/HostProcessTests.cs). Run the record tests
from the repository root with the .NET 10 SDK and synthetic test data.

```powershell
dotnet test InterfaceDB.Transport.Tests -c Release --filter "FullyQualifiedName~RecordAccess_"
dotnet test tests/InterfaceDB.Transport.Repositories.Tests -c Release --filter "FullyQualifiedName~RecordAccess_"
```

The Linux Docker/Keycloak script `tests/InterfaceDB.Authentication.KeycloakTests/run-typed-tests.ps1`
exercises the original opaque mode.

## Compare Windows x64 client startup

For an application that opens a new process often, try a ReadyToRun publish alongside
the ordinary build. Both commands below produce a framework-dependent .NET 10 client.
Run them from the repository root with the same SDK and a fresh output directory for
each build.

```powershell
$client = 'samples/InterfaceDB.TcpRepository.Client'
dotnet publish $client -c Release -r win-x64 --self-contained false -p:UseAppHost=false -p:PublishReadyToRun=false -o artifacts/client-il
dotnet publish $client -c Release -r win-x64 --self-contained false -p:UseAppHost=false -p:PublishReadyToRun=true -o artifacts/client-r2r
```

Supply the same signed-in test identity and use the same client settings and host for
both builds. Read an existing test profile from a fresh process each time.

```powershell
dotnet artifacts/client-il/InterfaceDB.TcpRepository.Client.dll /deployment/clientsettings.json read
dotnet artifacts/client-r2r/InterfaceDB.TcpRepository.Client.dll /deployment/clientsettings.json read
```

Alternate the order across several runs and check the returned value and revision.
Measure from process start to the first confirmed result. For a long-running application,
also measure later operations separately in one process. Compare deployed size and
memory before choosing a build. This option increases the size of the client and does
not require a server or database change. Retest on the actual deployment platform.
