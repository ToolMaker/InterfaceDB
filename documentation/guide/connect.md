<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Connect a second device

[InterfaceDB](../../README.md) › [Getting started](getting-started.md)

First decide whether the device should hold a copy. Use different configuration for a permanently connected desktop, a phone with intermittent connectivity and a disposable peer history.

| Goal | How it works |
| --- | --- |
| [Access a live database](../tcp-repository.md) | A typed client uses the server. This connector does not create a durable local replica. |
| [Keep a device copy](../local-remote-repositories.md) | Read locally first or prefer the remote. The client reconnects, renews subscriptions and reconciles changes. |
| [Share best-effort history](../peer-replicated-repository.md) | Peers keep records. The relay keeps allocation metadata. A record can be unavailable when its holders are offline. |

## Start with the live connection

1. [Run the host sample](../tcp-transport.md#run-the-host-sample) in a separate development environment. Configure TLS, a test dataset and the compatibility manifest.
2. [Select the sign-in mechanism](security.md) and define the server-side permissions and data scope. Use test identities.
3. Connect the [typed client](../../samples/InterfaceDB.TcpRepository.Client) using matching packages. Check an authorized read and a denied read before testing subscriptions.

## Keep a screen current

A TCP callback is a signal to fetch authorized current state. Several changes may share a signal. Subscribe, await registration and read the initial data. On disconnect, handle completion and renew the subscription. A managed local/remote repository automates the connection and catch-up cycle.

## Decide how to handle downtime

Local-first reads can use a valid local result immediately. Remote-first normally reads from the host. A classified network outage can allow an approved local fallback. Rejected credentials do not authorize offline access. An unknown save outcome needs reconciliation before retrying.

## What would you like to do next?

- [Use a JWT](jwt.md)
- [Use database accounts](password.md)
- [Register a signed setup](../server-managed-setups.md)
- [Recover a subscription](../tcp-repository.md#pubsub-and-reconnection)
- [Track failures and retries](../tcp-transport.md#failure-and-retry-contract)
- [Review read and write conflicts](../local-remote-repositories.md#writes-failures-and-conflicts)
- [Share the configured serializer](../serializer-configuration.md#sharing-with-the-tcp-connector)
- [Choose direct or managed routing](../network-managers.md)

---

[Choose another topic](topics.md) · [Getting started](getting-started.md) · [Compare features](../../README.md#compare-features)
