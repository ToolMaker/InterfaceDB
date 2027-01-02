// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Atlas.Internal;

internal interface IPlacementDirectory
{
    long Generation { get; }
    int SplitCount { get; }
    long PublicationFailures { get; }
    int KnownGroupCount { get; }
    string GroupDirectoryName(int group);
    PlacementRoute Route(string key);
    PlacementRoute RouteForWrite(string key);
    ValueTask<PlacementRoute> GetWriteRouteAsync(string key, CancellationToken cancellationToken);
    void Observe(string key, PlacementRoute route);
    ValueTask FlushMaintenanceAsync(CancellationToken cancellationToken = default);
}
