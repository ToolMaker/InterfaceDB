using Idb.Storage.Abstractions.Records;
using Idb.Storage.AtlasCore.Sessions;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Services.Migrations;

namespace Idb.Storage.AtlasCore;

/// <summary>Open only a private offline copy. Ordinary engine recovery can write checkpoints and leases.</summary>
public sealed class LegacyAtlasCoreStoreAdapter(AtlasCoreRepositoryOptions? options = null) : ILegacyStoreAdapter
{
    internal IStorageSessionFactory<AtlasCoreOptions, IAtlasCoreSession> SessionFactory { get; init; } =
        AtlasCoreSessionFactory.Instance;

    private readonly AtlasCoreRepositoryOptions _options = options ?? new();
    public ContractRepositoryType RepositoryType => ContractRepositoryType.AtlasCore;
    public string ContextProvider => "atlas-core";
    public string ProviderDirectory => _options.DirectoryName;

    public async ValueTask<ILegacyRecordSource> OpenSourceAsync(string versionDirectory, CancellationToken cancellationToken)
    {
        if (!File.Exists(Path.Combine(versionDirectory, "storage-format.idbatlas"))
            || !File.Exists(Path.Combine(versionDirectory, "transactions", "commits.idbatx"))
            || !Directory.EnumerateFiles(Path.Combine(versionDirectory, "group-sets"), "set-*.commit").Any())
            throw new InvalidDataException("The offline copy is missing AtlasCore metadata.");
        var store = await SessionFactory.OpenAsync(versionDirectory, _options.StoreOptions, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            if (!(await store.VerifyIntegrityAsync(cancellationToken).ConfigureAwait(false)).IsValid)
                throw new InvalidDataException("The offline AtlasCore integrity check failed.");
            return new Records(store);
        }
        catch
        {
            await store.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask<ILegacyRecordDestination> CreateDestinationAsync(string emptyVersionDirectory, CancellationToken cancellationToken)
    {
        if (Directory.EnumerateFileSystemEntries(emptyVersionDirectory).Any()) throw new IOException("Destination must be empty.");
        return new Records(await SessionFactory.OpenAsync(emptyVersionDirectory, _options.StoreOptions, cancellationToken)
            .ConfigureAwait(false));
    }

    private sealed class Records(IAtlasCoreSession store) : ILegacyRecordSource, ILegacyRecordDestination
    {
        public ValueTask<IReadOnlyList<string>> KeysAsync(CancellationToken cancellationToken)
            => store.GetKeysSnapshotAsync(cancellationToken);

        public async ValueTask<byte[]> ReadAsync(string key, CancellationToken cancellationToken)
            => await store.GetAsync(key, cancellationToken).ConfigureAwait(false) ?? throw new InvalidDataException();

        public ValueTask AddAsync(string key, byte[] payload, CancellationToken cancellationToken)
            => store.SaveOwnedAsync(key, payload, cancellationToken);

        public ValueTask DisposeAsync() => store.DisposeAsync();
    }
}
