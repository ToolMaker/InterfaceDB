using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Services.Migrations;
using Idb.Libraries.Implementation.Maintenance.Transfers;
using Idb.Libraries.Implementation.Extensions;

namespace Idb.Libraries.Implementation.Maintenance;

/// <summary>Offline, single-version File adapter. Extra files require operator review.</summary>
public sealed class LegacyFileStoreAdapter : ILegacyStoreAdapter
{
    private readonly string _extension;
    private readonly int _maximumBytes;

    public LegacyFileStoreAdapter(string extension = ".mpk", int maximumBytes = 256 * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        _maximumBytes = maximumBytes;
        _extension = TransferFileSystem.Component(extension.NormalizeExtension());
    }

    public ContractRepositoryType RepositoryType => ContractRepositoryType.FileSystem;
    public string ContextProvider => "file";
    public string? ProviderDirectory => null;

    public ValueTask<ILegacyRecordSource> OpenSourceAsync(string versionDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<ILegacyRecordSource>(new Source(versionDirectory, _extension, _maximumBytes));
    }

    public ValueTask<ILegacyRecordDestination> CreateDestinationAsync(string emptyVersionDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Directory.EnumerateFileSystemEntries(emptyVersionDirectory).Any()) throw new IOException("Destination must be empty.");
        return ValueTask.FromResult<ILegacyRecordDestination>(new Destination(emptyVersionDirectory, _extension));
    }

    private sealed class Source(string root, string extension, int maxBytes) : ILegacyRecordSource
    {
        public ValueTask<IReadOnlyList<string>> KeysAsync(CancellationToken cancellationToken)
        {
            var keys = new List<string>();
            foreach (var item in new DirectoryInfo(root).EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = TransferFileSystem.Component(item.Name);
                if ((item.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
                    || !relative.EndsWith(extension, StringComparison.Ordinal))
                    throw new InvalidDataException("The version directory contains an unexpected entry. Inspect the offline snapshot.");
                keys.Add(TransferFileSystem.Component(relative[..^extension.Length]));
            }
            return ValueTask.FromResult<IReadOnlyList<string>>(keys);
        }

        public async ValueTask<byte[]> ReadAsync(string key, CancellationToken cancellationToken)
        {
            using var stream = File.OpenRead(Path.Combine(root, TransferFileSystem.Component(key) + extension));
            if (stream.Length > maxBytes) throw new InvalidDataException();
            var bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            if (stream.Length != bytes.Length) throw new InvalidDataException();
            return bytes;
        }

        public ValueTask DisposeAsync() => default;
    }

    private sealed class Destination(string root, string extension) : ILegacyRecordDestination
    {
        public async ValueTask AddAsync(string key, byte[] payload, CancellationToken cancellationToken)
        {
            var path = Path.Combine(root, TransferFileSystem.Component(key) + extension);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }

        public ValueTask DisposeAsync() => default;
    }
}
