using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

/// <summary>
/// Optional repository capability that initializes storage and exposes the objects needed to
/// build volatile indexes in one hydration pass.
/// </summary>
/// <typeparam name="TContract">Contract type stored by the repository.</typeparam>
public interface IEnvelopeRepositoryInitializationStream<TContract>
    where TContract : class, IStoredContract<TContract>
{
    /// <summary>
    /// Initializes the repository without a separate eager payload pass and enumerates each live
    /// envelope once for index construction.
    /// </summary>
    IAsyncEnumerable<IObjectEnvelope<TContract>> InitializeAndEnumerateAsync(
        CancellationToken cancellationToken = default);

    // An embedded storage adapter may supply an ordered mix of validated values
    // and ordinary decoded rows. Keep existing providers on the envelope path.
    internal virtual IAsyncEnumerable<InitialIndexRow<TContract>>? TryInitializeIndex(CancellationToken token) => null;
}

internal readonly record struct InitialIndexRow<T>(string Key, Type Implementation, T? Instance, object?[]? Values)
    where T : class, IStoredContract<T>;
