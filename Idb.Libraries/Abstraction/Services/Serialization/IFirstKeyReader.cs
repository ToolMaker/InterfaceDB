using Idb.Libraries.Abstractions.Dtos;

namespace Idb.Libraries.Abstractions.Services.Serialization;

/// <summary>Optional first-match read returning a fully attached, isolated value. The provider
/// must apply the same readiness, access, key selection and cancellation rules as enumeration.</summary>
internal interface IFirstKeyReader<T> where T : class, IStoredContract<T>
{
    ValueTask<T?> ReadFirstAsync(string key, CancellationToken token);
}

/// <summary>Only layers that need no extra work on isolated key reads may forward this capability.
/// Other managers and decorators retain their full query pipeline.</summary>
internal interface IFirstKeyReaderProvider<T> where T : class, IStoredContract<T>
{
    IFirstKeyReader<T>? FirstKeyReader { get; }
}
