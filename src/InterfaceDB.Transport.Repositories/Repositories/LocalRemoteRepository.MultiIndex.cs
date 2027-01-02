// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;

namespace InterfaceDB.Networking.Tcp.Managed;

public sealed partial class LocalRemoteRepository<TContract> : IMultiIndexSource<TContract>, IPageRouter<TContract>
    where TContract : class, IStoredContract<TContract>
{
    ValueTask<IPage<TContract>> IPageRouter<TContract>.ReadPageAsync(
        Func<IRepository<TContract>, ValueTask<IPage<TContract>>> operation, CancellationToken token)
        => WithRepositoryAsync(operation, token);

    public IAsyncMultiIndexEnumerable<TContract> SearchIndexesAsync(MultiIndexQuery<TContract> query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        return query.AsStream("Multi-index search on the authorized version selected by the managed repository.",
            StreamAsync(repository => repository.SearchIndexesAsync(query, cancellationToken), cancellationToken));
    }
}
