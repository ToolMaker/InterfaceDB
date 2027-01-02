// Copyright (c) 2027 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Networking.Tcp.Repositories;

public sealed partial class TcpRepository<TContract> : IIndexPlacementHost
{
    bool IIndexPlacementHost.SupportsPlacement(IndexLocation location)
        => _options.RecordProjection is null && _options.ScopedKeys is null && _options.RecordSync is null
           && location switch
           {
               IndexLocation.Remote => CanSendSearch(),
               IndexLocation.Synchronized => !_options.UseServerSearch
                   && RepositorySearchIndex<TContract>.CanRetain(_options, _serializer),
               _ => false
           };
}
