<!--
Copyright (c) 2026 Ernie Gunning.

Licensed under the MIT License.
See LICENSES/MIT.txt in the project root for license terms.

https://github.com/ToolMaker/InterfaceDB
-->

# Local/remote and peer composition examples

These [MIT examples](../../LICENSES/MIT.txt) use the `InterfaceDB.Transport.Repositories` package.
The [database and transport terms](../../documentation/licensing.md) apply separately to those dependencies.
`ExampleComposition.cs` combines a local SegmentCore cache with the online TCP repository.
`PeerExampleComposition.cs` shows the peer relay composition.

The shared contract and connection examples are in `../InterfaceDB.TcpRepository.Client`.
See [managed setups](../../documentation/server-managed-setups.md) for new server-managed
applications and [peer replication](../../documentation/peer-replicated-repository.md).
Server data policies and TLS/JWT enforcement remain required where configured.
