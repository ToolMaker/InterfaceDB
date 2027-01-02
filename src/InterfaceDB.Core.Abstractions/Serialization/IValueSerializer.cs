// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Serialization;

/// <summary>A typed value without a database envelope, revision or storage identity.</summary>
public interface IValueSerializer<T>
{
    byte[] Serialize(T value);
    T Deserialize(ReadOnlyMemory<byte> bytes);
}
