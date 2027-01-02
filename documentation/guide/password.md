<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Use database usernames and passwords

[InterfaceDB](../../README.md) › [Getting started](getting-started.md) › [Security](security.md)

Use this path when the database host will manage accounts. It can authenticate a password directly. You do not need a separate token issuer for this provider.

## Choose the number of accounts

**SingleAccount** is one identity. Devices using the same login share that identity. **MultipleAccounts** supports separate identities and requires a partition policy for every store.

## Configure the provider

1. Use the [native account example](../../samples/InterfaceDB.TcpStore.Host/hostsettings.password.example.json). Set the authentication mode to `Provider` on both peers and retain TLS.
2. Configure the encrypted credential store and protect its key separately. The host stores salted hashes. Choose who may create accounts. Registration defaults to administrators. Public self-registration and disabling remote creation are separate choices.
3. Assign roles and any tenant or family memberships from a trusted administrative path. A new account does not grant itself membership.

## Test the access policy

Give two accounts the same sample order number in separate test datasets. Check that each sees only its own data. When opting into login per connection, verify account status, expiry and access after changes. Sharing a physical connection is never a permission grant.

## What would you like to do next?

- [Select an account or membership](scope.md)
- [Configure account creation](../native-account-authentication.md#configuration-and-account-creation)
- [Create a client login](../native-account-authentication.md#client-login-and-registration)
- [Enable login per TLS connection](../native-account-authentication.md#optional-login-per-tls-connection)
- [Protect the data files](encryption.md)

---

[Choose another topic](topics.md) · [Getting started](getting-started.md) · [Compare features](../../README.md#compare-features)
