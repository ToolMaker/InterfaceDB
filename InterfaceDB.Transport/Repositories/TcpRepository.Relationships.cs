// Copyright (c) 2027 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Relationships;

namespace InterfaceDB.Networking.Tcp.Repositories;

public sealed partial class TcpRepository<TContract> : IRelationshipSnapshotSource<TContract>
    where TContract : class, IStoredContract<TContract>
{
    ValueTask<string> IRelationshipSnapshotSource<TContract>.GetRelationshipIdentityAsync(CancellationToken token)
        => GetCacheIdentityAsync(token);
}
