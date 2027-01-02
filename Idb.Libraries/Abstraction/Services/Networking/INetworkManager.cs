// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Networking.Routing;

/// <summary>Read one committed route at the start of a message or connection.
/// A null result means a managed flow is currently unavailable. Never bypass it by sending direct.</summary>
public interface INetworkManager
{
    NetworkRoute? GetRoute(NetworkFlow flow);
}

/// <summary>Identity of a directed stream. Use different stream names for independent
/// subscriptions or workloads, even when they share the same endpoints.</summary>
public sealed record NetworkFlow
{
    public NetworkFlow(string source, string destination, string stream)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentException.ThrowIfNullOrWhiteSpace(stream);
        if (source == destination)
            throw new ArgumentException("A network flow requires distinct endpoints.", nameof(destination));
        Source = source;
        Destination = destination;
        Stream = stream;
    }

    public string Source { get; }
    public string Destination { get; }
    public string Stream { get; }
}
