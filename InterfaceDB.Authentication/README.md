<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# InterfaceDB.Authentication

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/licensing.md).

**Preview.25**

Rebuild clients and hosts together against the InterfaceDB namespaces. Review query permissions for each account and token provider.

Authenticate InterfaceDB clients with JWT access tokens or native database accounts. Includes token providers and optional password login per TLS connection.

[Choose a login](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/security.md) · [JWT and Keycloak](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/jwt.md) · [Username and password](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/password.md)

```powershell
dotnet add package InterfaceDB.Authentication --version 1.0.0-preview.25
```

## Choose how the caller signs in

- `JwtAccessTokenValidator`: exact configured issuer/audience, signature, type, lifetime and claims.
- `FixedAccessTokenProvider`: an access token supplied by the application.
- `ClientCredentialsAccessTokenProvider`: token acquisition for trusted services.

Native clients use their application's OAuth/OIDC login and token refresh. Service secrets
belong in trusted services. Authentication must be combined with application authorization.

For server-managed usernames and passwords, follow the [native account guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/native-account-authentication.md) to configure account storage, registration permissions and the client login.

[Password login per TLS connection](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/native-account-authentication.md#optional-login-per-tls-connection) is opt-in on both peers. Reusing a connection still requires current account and access checks. A [shared index](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/indexes.md) grants no permission.

## Decide which data a caller can use

Map a validated JWT, native account or custom provider to a stable account and named memberships. See [identity mapping](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/repository-access.md#map-a-login-once-in-the-authentication-provider).

The TCP host enforces store permissions and the [data access policy](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/data-access-policies.md). Choose [shared, per-user or membership access](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/guide/scope.md) for each contract. A local embedded app can use InterfaceDB without this package.

## Versions and support

Use matching InterfaceDB package versions. [Preview.25 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview25-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.25/documentation/README.md)

InterfaceDB runs on managed .NET 10.

[Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
