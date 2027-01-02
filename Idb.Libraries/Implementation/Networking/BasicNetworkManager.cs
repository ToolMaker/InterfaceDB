// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Networking.Routing;

/// <summary>Direct delivery to the configured destination. Does no I/O and starts no workers.</summary>
public sealed class BasicNetworkManager : INetworkManager
{
    public NetworkRoute GetRoute(NetworkFlow flow) => new(flow);
}
