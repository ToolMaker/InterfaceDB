<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Choose whose records a caller can see

[InterfaceDB](../../README.md) › [Getting started](getting-started.md) › [Security](security.md)

Choose the boundary for each stored interface. An application can keep private orders, a calendar shared by a family and a catalogue shared with approved accounts in separate repositories.

| Interface example | Declaration or policy | Who can see the records |
| --- | --- | --- |
| Order history | `[StorageAccess(StorageAccessMode.User)]` | The authenticated account in its authority. |
| Family calendar | `[StorageAccess(StorageAccessMode.Membership, "Family")]` | Accounts authorized for the selected family. |
| Organization records | A server-side claim or membership policy mapped to a trusted tenant identifier. | Approved members of that particular tenant. |
| Catalogue | `[StorageAccess(StorageAccessMode.Shared)]` | Authorized readers of that shared dataset where the host allows it. |

## Keep the decision on the host

Register the trusted interface on the host and authorize the operation. Supply the membership mapping through the identity provider. A requested group can choose from approved memberships only. Select one data policy per dataset. A native multi-account host requires a partitioned policy and rejects unrestricted access.

## Check the client copy

A managed local/remote setup selects the approved dataset before sending records. Use a separate authority and repository per login and dataset. On sign-out, clear the trusted account session and detach the previous view. Protect local files independently. A connected application and someone reading files on the device have different access paths.

## Test your decision

Use distinct test accounts. Verify same-number orders cannot cross private datasets. Then verify two approved family members can see their shared calendar, an unrelated account cannot, and the same rules apply to pages and subscriptions.

## What would you like to do next?

- [Register the trusted interface](../repository-access.md#register-the-trusted-interface-on-the-host)
- [Map a trusted login](../repository-access.md#map-a-login-once-in-the-authentication-provider)
- [Use a tenant claim](../data-access-policies.md)
- [Check what reaches the device](../repository-access.md#what-reaches-the-device)
- [Protect local files](encryption.md)

---

[Choose another topic](topics.md) · [Getting started](getting-started.md) · [Compare features](../../README.md#compare-features)
