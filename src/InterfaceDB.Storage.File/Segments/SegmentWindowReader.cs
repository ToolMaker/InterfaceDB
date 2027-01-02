// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files.Contracts;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.Files.Segments;

/// <summary>Positional reads on a borrowed segment handle, confined to the caller's window.</summary>
public sealed class SegmentWindowReader : ISegmentWindowReader
{
    public static SegmentWindowReader Instance { get; } = new();

    public int Read(SafeFileHandle handle, Span<byte> destination, long offset, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < destination.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = RandomAccess.Read(handle, destination[total..], checked(offset + total));
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    public async ValueTask<int> ReadAsync(SafeFileHandle handle, Memory<byte> destination, long offset,
        CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = await RandomAccess.ReadAsync(handle, destination[total..], checked(offset + total),
                cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }
        return total;
    }
}
