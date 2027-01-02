// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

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

/// <summary>
/// Optional projection for rebuilding embedded metadata-only indexes. In addition
/// to the scalar reader guarantees, return the enrolled runtime type and the exact
/// stored implementation identity and cache flag. Decline encrypted fields,
/// extension metadata and anything that requires application-level decoding.
/// </summary>
public interface IScalarEnvelopeIndexReader : IScalarEnvelopeReader
{
    bool TryReadIndex(ReadOnlyMemory<byte> payload, string expectedKey, string expectedVersion,
        out ScalarEnvelopeIndexRow row);
}

/// <summary>Validated metadata and direct contract values in the requested index order.</summary>
public readonly record struct ScalarEnvelopeIndexRow(
    Type Implementation, string? ImplementationTypeName, bool CacheObjectInstance, long Revision, object?[] Values);
