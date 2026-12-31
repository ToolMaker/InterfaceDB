using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

/// <summary>Read one committed file through the normal verification and decryption path, without retaining its object.</summary>
public interface IReportObjectReader<T> where T : class, IStoredContract<T>
{
    ValueTask<T> ReadForReportAsync(FileInfo file, CancellationToken cancellationToken = default);
}
