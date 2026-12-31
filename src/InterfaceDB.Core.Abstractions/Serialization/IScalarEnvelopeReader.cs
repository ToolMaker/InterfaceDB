using InterfaceDB.Contracts;

namespace InterfaceDB.Serialization;

/// <summary>
/// Optional, registration-scoped projection of plain envelopes. Bind only direct, stable,
/// side-effect-free contract properties in the supplied order. An empty list requests
/// validated metadata only. Return null when a complete validation cannot be provided.
/// </summary>
public interface IScalarEnvelopeReaderFactory<T> where T : class, IStoredContract<T>
{
    IScalarEnvelopeReader? BindScalarReader(IReadOnlyList<string> properties);
}

/// <summary>
/// A thread-safe reader bound to one serializer, allowlist and ordered set of properties.
/// Only return true after verifying the entire envelope and entity against the same schema,
/// types, key, contract version and limits used by normal decoding. Return false to request
/// normal decoding. Never retain the input. A successful result transfers ownership of the
/// scalar array to the caller. Revision coverage remains the caller's responsibility.
/// </summary>
public interface IScalarEnvelopeReader
{
    bool TryRead(ReadOnlyMemory<byte> payload, string expectedKey, string expectedVersion,
        out long revision, out object?[] values);
}
