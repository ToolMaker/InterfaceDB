<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Use JWT with Keycloak

[InterfaceDB](../../README.md) › [Getting started](getting-started.md) › [Security](security.md)

Use this path when a trusted identity provider already issues access tokens. You need a TCP host and its TLS certificate. A local File project can stay independent of this setup.

## Connect the issuer to the host

1. Start from the [JWT sample configuration](../../samples/InterfaceDB.TcpStore.Host/hostsettings.jwt.example.json). Set `JwtBearer` on both peers. Keep server certificate and hostname validation enabled.
2. Configure the exact issuer, storage audience, trusted signing algorithms and required scopes using the [host settings](../jwt-authentication.md#host-configuration). Supply secrets through the deployment’s secret provider.
3. The client supplies a current access token. The host checks the signature, issuer, audience and lifetime. Authorize the alias and operation before selecting the permitted dataset.

## Choose the identity

For personal records, the issuer and subject identify the caller. For a family, map a trusted membership claim on the server. A service token identifies its service. Using one service identity for every device does not distinguish the people using those devices.

## Verify with test data

Confirm an allowed read with the correct identity and a rejected operation without the required scope. Use two test accounts and confirm that one cannot read the other’s records. Check token expiration and reconnect behavior before enabling remote subscriptions.

## What would you like to do next?

- [Select an account or membership](scope.md)
- [Supply an access token](../jwt-authentication.md#supplying-a-token)
- [Acquire a service token](../jwt-authentication.md#acquiring-a-service-token-first)
- [Verify the deployment](../jwt-authentication.md#verification)
- [Return to remote access](connect.md)

---

[Choose another topic](topics.md) · [Getting started](getting-started.md) · [Compare features](../../README.md#compare-features)
