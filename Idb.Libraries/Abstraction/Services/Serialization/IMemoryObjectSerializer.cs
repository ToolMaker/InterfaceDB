// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Serialization;

/// <summary>Optional deserialization from a bounded borrowed buffer.</summary>
public interface IMemoryObjectSerializer<TContract>
    where TContract : class, IStoredContract<TContract>
{
    /// <summary>
    /// Materializes an independent envelope. Neither the envelope nor its values may retain
    /// references to <paramref name="data"/> after this method returns.
    /// </summary>
    IObjectEnvelope<TContract> DeserializeMemory(ReadOnlyMemory<byte> data);
}
