using InterfaceDB.Engine.Storage.Files.Contracts;

namespace InterfaceDB.Engine.Storage.Files;

/// <summary>Stateless file handles for the local record adapter.</summary>
public sealed class FileRecordStorage : IFileRecordReader, IFileProposalWriter
{
    public static FileRecordStorage Instance { get; } = new();

    private const FileOptions AccessOptions = FileOptions.Asynchronous | FileOptions.SequentialScan;

    public ValueTask<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default)
        => OpenReadAsync(path, 1, cancellationToken);

    internal static ValueTask<Stream> OpenReadAsync(string path, int bufferSize, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows() && WindowsFilePublication.PendingReplacement(path) is { } pending)
            return OpenAfterPublicationAsync(pending, path, bufferSize, token);
        return ValueTask.FromResult(OpenSnapshot(path, bufferSize));
    }

    private static async ValueTask<Stream> OpenAfterPublicationAsync(Task pending, string path, int bufferSize,
        CancellationToken token)
    {
        await pending.WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return OpenSnapshot(path, bufferSize);
    }

    private static Stream OpenSnapshot(string path, int bufferSize)
        => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize, AccessOptions);

    public Stream CreateProposal(string path, int bufferSize, bool writeThrough)
        => new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = WriteOptions(writeThrough),
            BufferSize = bufferSize
        });

    public async ValueTask WriteProposalAsync(string path, ReadOnlyMemory<byte> payload, bool writeThrough,
        CancellationToken cancellationToken)
    {
        using var handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            options: WriteOptions(writeThrough));
        var started = StoragePhaseTrace.Start();
        await RandomAccess.WriteAsync(handle, payload, 0, cancellationToken).ConfigureAwait(false);
        StoragePhaseTrace.Written(StorageLog.FileProposal, payload.Length, started, writeThrough);
    }

    private static FileOptions WriteOptions(bool writeThrough)
        => AccessOptions | (writeThrough ? FileOptions.WriteThrough : FileOptions.None);
}
