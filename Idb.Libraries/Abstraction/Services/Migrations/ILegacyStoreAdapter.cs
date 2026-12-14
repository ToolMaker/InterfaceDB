using Idb.Libraries.Abstractions.Enums;

namespace Idb.Libraries.Abstractions.Services.Migrations;

/// <summary>Offline access to one physical version. Implementations must never create a missing source.</summary>
public interface ILegacyStoreAdapter
{
    ContractRepositoryType RepositoryType { get; }
    string ContextProvider { get; }
    string? ProviderDirectory { get; }
    ValueTask<ILegacyRecordSource> OpenSourceAsync(string versionDirectory, CancellationToken cancellationToken);
    ValueTask<ILegacyRecordDestination> CreateDestinationAsync(string emptyVersionDirectory, CancellationToken cancellationToken);
}

/// <summary>Reads physical keys and exact persisted bytes without a live repository or notifications.</summary>
public interface ILegacyRecordSource : IAsyncDisposable
{
    ValueTask<IReadOnlyList<string>> KeysAsync(CancellationToken cancellationToken);
    ValueTask<byte[]> ReadAsync(string key, CancellationToken cancellationToken);
}

/// <summary>Writes a new store only. The offline tool reopens it for read-back before publication.</summary>
public interface ILegacyRecordDestination : IAsyncDisposable
{
    ValueTask AddAsync(string key, byte[] payload, CancellationToken cancellationToken);
}
