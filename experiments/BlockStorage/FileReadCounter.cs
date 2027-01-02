// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Files.Segments;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Development.Experiments.BlockStorage.Comparison;

internal sealed record FileReadCounts(int Calls, long Bytes);

internal sealed class FileReadCounter : ISegmentWindowReader
{
    private int _calls;
    private long _bytes;
    internal void Reset() => (_calls, _bytes) = (0, 0);
    internal FileReadCounts Snapshot => new(_calls, _bytes);
    public int Read(SafeFileHandle file, Span<byte> destination, long offset, CancellationToken token)
    {
        _calls++;
        var read = SegmentWindowReader.Instance.Read(file, destination, offset, token);
        _bytes += read;
        return read;
    }
    public ValueTask<int> ReadAsync(SafeFileHandle file, Memory<byte> destination, long offset, CancellationToken token)
        => ValueTask.FromResult(Read(file, destination.Span, offset, token));
}
