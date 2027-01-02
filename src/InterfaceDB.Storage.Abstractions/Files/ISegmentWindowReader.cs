// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.Files.Contracts;

/// <summary>
/// Reads an already planned segment window. Implementations are trusted, thread-safe application services.
/// The engine owns the open read handle and the buffer. Do not close, retain, resize or reuse either one.
/// Complete all I/O before returning, including on cancellation. Return the number of bytes filled.
/// A short read signals end of file. The provider rejects it before parsing any frames.
/// </summary>
public interface ISegmentWindowReader
{
    int Read(SafeFileHandle handle, Span<byte> destination, long offset, CancellationToken cancellationToken);
    ValueTask<int> ReadAsync(SafeFileHandle handle, Memory<byte> destination, long offset,
        CancellationToken cancellationToken);
}
