using Idb.Libraries.Abstractions.Services.Networking;

namespace Idb.Libraries.Implementation.Networking;

/// <summary>Direct delivery to the configured destination. Does no I/O and starts no workers.</summary>
public sealed class BasicNetworkManager : INetworkManager
{
    public NetworkRoute GetRoute(NetworkFlow flow) => new(flow);
}
