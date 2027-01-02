// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics.CodeAnalysis;
using InterfaceDB.Contracts;

namespace InterfaceDB.Serialization;

/// <summary>
/// Optional support for binding indexed contract properties to a serializer's existing
/// field order. Return null if the requested properties are not direct stable scalars.
/// </summary>
public interface IScalarEnvelopeWriterFactory<T> where T : class, IStoredContract<T>
{
    IScalarEnvelopeWriter<T>? BindScalarWriter(IReadOnlyList<string> properties);
}

/// <summary>
/// A thread-safe writer bound at repository construction. A successful call returns
/// the ordinary complete payload and the exact scalar values encoded, in requested
/// order. Both arrays transfer to the engine. Return false without changing the
/// envelope if its shape requires normal serialization and index extraction.
/// </summary>
public interface IScalarEnvelopeWriter<T> where T : class, IStoredContract<T>
{
    bool TrySerialize(IObjectEnvelope<T> envelope, [NotNullWhen(true)] out byte[]? payload,
        [NotNullWhen(true)] out object?[]? values);
}
