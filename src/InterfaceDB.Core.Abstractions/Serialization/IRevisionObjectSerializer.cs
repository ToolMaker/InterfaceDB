// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Serialization;

/// <summary>Explicit opt-in to round-tripping revisions and reading committed metadata without materializing an entity.</summary>
public interface IRevisionObjectSerializer<TContract> : IObjectSerializer<TContract>
    where TContract : class, IStoredContract<TContract>
{
    long ReadRevision(ReadOnlyMemory<byte> payload);
    ValueTask<long> ReadRevisionAsync(Stream source, CancellationToken cancellationToken = default);
}
