// Copyright (c) 2027 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.Files.Contracts;

/// <summary>Optional capability of a physical file system. Return null before any submission
/// when bypassing the page cache is unsupported. The original handle stays owned by the caller.</summary>
public interface IDirectFileSystem
{
    IDirectFileWriter? TryOpenDirectWriter(SafeFileHandle file, string directory);
}

/// <summary>One open file with a single append owner. The handle identifies the same
/// file as the original, and is used for the full barrier when requested.</summary>
public interface IDirectFileWriter : IDisposable
{
    SafeFileHandle Handle { get; }
    /// <summary>Required offset and length multiple. The writer handles buffer alignment.</summary>
    int Alignment { get; }
    /// <summary>Write the whole range or throw. The caller never retries a submitted write.</summary>
    void Write(ReadOnlySpan<byte> bytes, long offset);
}
