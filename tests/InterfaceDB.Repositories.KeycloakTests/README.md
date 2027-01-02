<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Keycloak composition integration tests

These acceptance tests add local/remote composition to the public Keycloak
fixtures. They require Docker with Linux containers and the explicitly selected
Keycloak image. Run `run-typed-tests.ps1` from this directory after following
`tests/InterfaceDB.Authentication.KeycloakTests/README.md` at the repository root.
The regular build compiles these tests. The NuGet release workflow runs them against
an isolated Keycloak instance. Local development can run them on demand.
