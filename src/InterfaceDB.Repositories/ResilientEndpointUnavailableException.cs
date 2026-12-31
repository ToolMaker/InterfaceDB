using InterfaceDB.Repositories.Synchronization;

namespace InterfaceDB.Repositories.Resilient;

/// <summary>
/// Explicitly marks a provider failure as temporary endpoint unavailability.
/// </summary>
public sealed class ResilientEndpointUnavailableException : RepositoryEndpointUnavailableException
{
    public ResilientEndpointUnavailableException(string message)
        : base(message)
    {
    }

    public ResilientEndpointUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
