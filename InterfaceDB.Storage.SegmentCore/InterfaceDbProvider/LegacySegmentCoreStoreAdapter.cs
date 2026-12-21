using Idb.Storage.Abstractions.Records;
using Idb.Storage.SegmentCore.Sessions;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Services.Migrations;

namespace Idb.Storage.SegmentCore;

/// <summary>Open only a private offline copy. Ordinary engine recovery can write checkpoints and leases.</summary>
public sealed class LegacySegmentCoreStoreAdapter(SegmentCoreRepositoryOptions? options = null) : ILegacyStoreAdapter
{
    internal IStorageSessionFactory<SegmentCoreOptions, ISegmentCoreSession> SessionFactory { get; init; } =
        SegmentCoreSessionFactory.Instance;

    private readonly SegmentCoreRepositoryOptions _options = options ?? new();
    public ContractRepositoryType RepositoryType => ContractRepositoryType.SegmentCore;
    public string ContextProvider => "segment-core";
    public string ProviderDirectory => _options.DirectoryName;

    public async ValueTask<ILegacyRecordSource> OpenSourceAsync(string versionDirectory, CancellationToken cancellationToken)
    {
        var transaction = _options.StoreOptions.TransactionProtocol == SegmentCoreTransactionProtocol.MutationWriteAheadLog
            ? "mutation-wal.idbwal" : "commit-journal.idbtxn";
        if (!File.Exists(Path.Combine(versionDirectory, "storage-format.manifest"))
            || !File.Exists(Path.Combine(versionDirectory, "striped-log.manifest"))
            || !File.Exists(Path.Combine(versionDirectory, "transaction-protocol.manifest"))
            || !File.Exists(Path.Combine(versionDirectory, "transactions", transaction)))
            throw new InvalidDataException("The offline copy is missing SegmentCore metadata.");
        var store = await SessionFactory.OpenAsync(versionDirectory, _options.StoreOptions, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            if (!(await store.VerifyIntegrityAsync(cancellationToken).ConfigureAwait(false)).IsValid)
                throw new InvalidDataException("The offline SegmentCore integrity check failed.");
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

    private sealed class Records(ISegmentCoreSession store) : ILegacyRecordSource, ILegacyRecordDestination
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
