<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Choose who can use the database

[InterfaceDB](../../README.md) › [Getting started](getting-started.md)

The local sample runs without a login server. When you host a store, decide who may connect, what operations they may perform and which data they may receive. Protecting the files is a separate decision.

## 1. Choose how callers sign in

| What you already have | Where to begin |
| --- | --- |
| Keycloak or a trusted token issuer | [Validate a JWT access token](jwt.md) |
| A server-owned set of accounts | [Configure usernames and passwords](password.md) |
| A client certificate deployment | [Check certificate admission and identity handling](../security.md#authentication-authorization-and-data-boundaries) |

Certificate-only admission needs a suitable identity mapping or policy for partitioned access. Token-based subject and claim policies need the corresponding validated identity.

## 2. Choose the data boundary

A role can allow someone to read orders. A data policy chooses whose orders that reader can receive. The server makes both decisions. A client-supplied name, record number or event filter does not establish authority.

[Choose user, family, tenant or shared data](scope.md).

## 3. Decide what to encrypt

TLS protects the connection. A separate choice controls the files. For sensitive records, choose [encryption and key management](encryption.md) before writing live data.

## What would you like to do next?

- [Configure JWT and Keycloak](jwt.md)
- [Create native accounts](password.md)
- [Decide who can see which records](scope.md)
- [Encrypt stored data](encryption.md)
- [See the access-policy costs](../data-access-policies.md#choosing-a-policy-for-performance)

---

[Choose another topic](topics.md) · [Getting started](getting-started.md) · [Compare features](../../README.md#compare-features)
