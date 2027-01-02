// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Files.Contracts;

/// <summary>
/// Opens one snapshot at a time. Read handles must allow atomic replacement and must
/// be disposed by the caller. The adapter checks the stream length before allocating a buffer.
/// A pending replacement can delay opening a snapshot. Honor cancellation while waiting.
/// </summary>
public interface IFileRecordReader
{
    ValueTask<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default);
}

/// <summary>
/// Write only newly created staging files. The owner controls validation, publication,
/// recovery, cleanup and the requested durability. Closing a proposal does not publish it.
/// </summary>
public interface IFileProposalWriter
{
    Stream CreateProposal(string path, int bufferSize, bool writeThrough);

    /// <summary>Optional direct proposal writes. Legacy writers retain their original path.</summary>
    ValueTask WriteDirectProposalAsync(string path, ReadOnlyMemory<byte> payload, bool writeThrough,
        IDurableFileSystem files, CancellationToken cancellationToken) =>
        WriteProposalAsync(path, payload, writeThrough, cancellationToken);
    ValueTask WriteProposalAsync(string path, ReadOnlyMemory<byte> payload, bool writeThrough,
        CancellationToken cancellationToken);
}
