// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files.Contracts;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.Files;

// Access is serialized by the owner's existing append gate. No extra task, queue or lock
// in the normal path. The caller still owns the ordinary handle and the commit boundary.
internal static class CommitOutput
{
    internal static IDirectFileWriter? Open(IDurableFileSystem files, SafeFileHandle handle, string directory,
        StorageWriteOptions options)
    {
        options.Validate();
        if (options.Path != StorageWritePath.PreferDirect || files is not IDirectFileSystem supported)
            return null;
        var writer = supported.TryOpenDirectWriter(handle, directory);
        if (writer is null) return null;
        if (writer.Alignment is > 0 and <= 4096 && 4096 % writer.Alignment == 0) return writer;
        writer.Dispose();
        return null;
    }

    // Do not pad a native record, rewrite a previous transaction or retry a partially
    // completed direct write. The buffered pieces never overlap a direct page.
    internal static void Write(SafeFileHandle file, IDirectFileWriter direct, ReadOnlySpan<byte> data, long offset)
    {
        const int page = 4096;
        int start = (int)(-offset & (page - 1));
        int bytes = data.Length <= start ? 0 : (data.Length - start) & -page;
        if (bytes == 0)
            RandomAccess.Write(file, data, offset);
        else
        {
            if (start != 0) RandomAccess.Write(file, data[..start], offset);
            direct.Write(data.Slice(start, bytes), checked(offset + start));
            int last = start + bytes;
            if (last != data.Length) RandomAccess.Write(file, data[last..], checked(offset + last));
        }
        if (CommitEvents.Log.IsEnabled()) CommitEvents.Log.DirectWrite(bytes, data.Length - bytes);
    }

    internal static ValueTask WriteAsync(SafeFileHandle file, IDirectFileWriter? direct, ReadOnlyMemory<byte> data,
        long offset, CancellationToken token)
    {
        if (direct is null) return RandomAccess.WriteAsync(file, data, offset, token);
        token.ThrowIfCancellationRequested();
        Write(file, direct, data.Span, offset);
        return default;
    }
}
