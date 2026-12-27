# InterfaceDB.Authentication

Authenticate InterfaceDB clients with JWT access tokens or native database accounts. Includes token providers and optional password login per TLS connection.

[Choose a login](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/guide/security.md) · [JWT and Keycloak](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/guide/jwt.md) · [Username and password](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/guide/password.md)

```powershell
dotnet add package InterfaceDB.Authentication --version 1.0.0-preview.24
```

## Choose how the caller signs in

- `JwtAccessTokenValidator`: exact configured issuer/audience, signature, type, lifetime and claims.
- `FixedAccessTokenProvider`: an access token supplied by the application.
- `ClientCredentialsAccessTokenProvider`: token acquisition for trusted services.

Native clients use their application's OAuth/OIDC login and token refresh. Service secrets
belong in trusted services. Authentication must be combined with application authorization.

For server-managed usernames and passwords, follow the [native account guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/native-account-authentication.md) to configure account storage, registration permissions and the client login.

[Password login per TLS connection](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/native-account-authentication.md#optional-login-per-tls-connection) is opt-in on both peers. Reusing a connection still requires current account and access checks. A [shared index](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/indexes.md) grants no permission.

## Decide which data a caller can use

Map a validated JWT, native account or custom provider to a stable account and named memberships. See [identity mapping](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/repository-access.md#map-a-login-once-in-the-authentication-provider).

The TCP host enforces store permissions and the [data access policy](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/data-access-policies.md). Choose [shared, per-user or membership access](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/guide/scope.md) for each contract. A local embedded app can use InterfaceDB without this package.

## Versions and support

Use matching InterfaceDB package versions. [Preview.24 upgrade guide](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/documentation/preview24-release-notes.md) · [Preview history](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview-history.md) · [Documentation](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/README.md)

InterfaceDB runs on managed .NET 10. The project plans future Rust engine work. Long-term C# support remains undecided, with no retirement date set.

[MIT license](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE) · [Voluntary sponsorship](https://github.com/ToolMaker/InterfaceDB/blob/main/SPONSORING.md) · [Report an issue](https://github.com/ToolMaker/InterfaceDB/issues)
