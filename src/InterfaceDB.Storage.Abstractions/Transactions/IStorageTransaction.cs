namespace InterfaceDB.Engine.Storage.Transactions;

/// <summary>Controls a transaction owned by one storage engine.</summary>
/// <remarks>A failed commit can leave the outcome unknown. Consult the provider before retrying.</remarks>
public interface IStorageTransaction : IAsyncDisposable
{
    Guid Id { get; }

    ValueTask CommitAsync(CancellationToken cancellationToken = default);

    ValueTask RollbackAsync(CancellationToken cancellationToken = default);
}
