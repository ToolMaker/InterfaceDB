// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files;

namespace InterfaceDB.Engine.Revisions;

internal sealed class StoreRevisionClock : IRevisionTimestampGenerator, IRevisionFloor
{
    private readonly FileRevisionClock _clock;

    internal StoreRevisionClock(string root, IFilePublication? publication = null)
    {
        publication ??= PlatformFilePublication.Instance;
        _clock = new FileRevisionClock(root, new MonotonicRevisionClock().Next,
            publication.EnsureDirectory, publication.Replace, publication.FlushFile);
    }

    public long ReadRevisionFloor() => _clock.ReadRevisionFloor();
    public long Next(long observed) => _clock.Next(observed);
}
