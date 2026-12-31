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
    ValueTask WriteProposalAsync(string path, ReadOnlyMemory<byte> payload, bool writeThrough,
        CancellationToken cancellationToken);
}
