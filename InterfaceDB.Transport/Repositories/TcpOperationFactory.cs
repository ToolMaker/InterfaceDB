// Copyright (c) 2027 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp.Repositories;

internal interface ITcpOperationEnvelopes<T> : IEnvelopeRepository<T> where T : class, IStoredContract<T>
{
    ValueTask InitializeDirectoryAsync(bool batchChanges, CancellationToken cancellationToken, string? existingKey = null);
    ValueTask<IReadOnlyCollection<string>?> OpenWriteWindowAsync(bool batchChanges, CancellationToken token);
    ValueTask<bool> PrepareSearchAsync(RepositorySearchIndex<T> index, Expression<Func<T, bool>>? predicate,
        CancellationToken token, AuthorizedSearchPage<T>? page = null, StaleSearchReferenceException? recovery = null);
}

// Services are owned by a single authorized operation, including retries after
// a confirmed stale read. Only the factories and approved directories are reused.
internal interface ITcpOperationFactory<T> where T : class, IStoredContract<T>
{
    ITcpOperationEnvelopes<T> CreateEnvelopes(TcpRepositoryOptions<T> options, TcpRepository<T>.PreparedSource source,
        IObjectSerializer<T> serializer, EncodedEnvelopeSerializer<T>? codec, string encryptionProvider,
        IEnvelopeLifecycle<T> lifecycle, IEnvelopeStorageIdentityFactory<T> identity,
        Func<string, CancellationToken, ValueTask<T?>> readFresh, RepositoryKeyDirectory? directory,
        bool validateIndexGetters, bool sequentialRead);
    IIndexManager<T> CreateIndexes(IEnvelopeRepository<T> envelopes, StoragePolicy policy, SearchIndexServices services,
        bool indexed);
    IEnvelopeMetadataRepository<T> CreateRepository(IIndexManager<T> indexes, TcpRepositoryOptions<T> options,
        StoragePolicy policy, IEnvelopeLifecycle<T> lifecycle, IEnvelopeRepository<T> envelopes);
}

internal sealed partial class TcpRepositoryFactory<T> : ITcpOperationFactory<T> where T : class, IStoredContract<T>
{
    public ITcpOperationEnvelopes<T> CreateEnvelopes(TcpRepositoryOptions<T> options, TcpRepository<T>.PreparedSource source,
        IObjectSerializer<T> serializer, EncodedEnvelopeSerializer<T>? codec, string encryptionProvider,
        IEnvelopeLifecycle<T> lifecycle, IEnvelopeStorageIdentityFactory<T> identity,
        Func<string, CancellationToken, ValueTask<T?>> readFresh, RepositoryKeyDirectory? directory,
        bool validateIndexGetters, bool sequentialRead)
        => new RemoteEnvelopeRepository<T>(options, source.Store, serializer, codec, encryptionProvider, lifecycle,
            identity, readFresh, directory, source.SnapshotCursor, validateIndexGetters, source.Matches, sequentialRead);

    public IIndexManager<T> CreateIndexes(IEnvelopeRepository<T> envelopes, StoragePolicy policy,
        SearchIndexServices services, bool indexed)
        => indexed ? new SearchIndexManager<T>(envelopes, policy, null, services) : new PassthroughIndexManager<T>(envelopes);

    public IEnvelopeMetadataRepository<T> CreateRepository(IIndexManager<T> indexes, TcpRepositoryOptions<T> options,
        StoragePolicy policy, IEnvelopeLifecycle<T> lifecycle, IEnvelopeRepository<T> envelopes)
        => new InterfaceRepositoryDb<T>(indexes, options.Contract, policy, lifecycle, envelopes,
            options.CommitDurability, changes: null);
}
