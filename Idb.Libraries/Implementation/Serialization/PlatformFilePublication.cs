using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Storage.Files;

namespace Idb.Libraries.Implementation.Serialization;

/// <summary>One publisher owns the pending directory barriers for this instance.</summary>
public sealed class PlatformFilePublication : IFilePublication
{
    public static PlatformFilePublication Instance { get; } = new();
    private readonly FilePublisher _publisher = new();

    public void EnsureDirectory(string directoryPath) => _publisher.EnsureDirectory(directoryPath);
    public void Replace(string stagedPath, string destinationPath) => _publisher.Replace(stagedPath, destinationPath);
    public void Delete(string path) => _publisher.Delete(path);
    public void FlushDirectory(string directoryPath) => _publisher.FlushDirectory(directoryPath);
}
