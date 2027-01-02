// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Serialization;

/// <summary>
/// An envelope serializer that preserves both ciphertext and compressed string frames.
/// A decorator can forward this capability from its underlying serializer. A custom codec
/// can use <see cref="Export"/> before writing and <see cref="Import"/> after reading.
/// </summary>
public interface IStorageFieldTableSerializer
{
    bool SupportsStorageFieldTable => true;

    /// <summary>Returns the complete wire table. Copy private frames before passing them to application code.</summary>
    public static IDictionary<string, EncryptedFieldValue> Export(IDictionary<string, EncryptedFieldValue> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        return StorageFieldMap.ForWire(fields, copyFrames: true);
    }

    /// <summary>Returns the logical ciphertext dictionary with owned compressed frames attached.</summary>
    public static IDictionary<string, EncryptedFieldValue> Import(IDictionary<string, EncryptedFieldValue> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        return StorageFieldMap.FromWire(fields, copyFrames: true);
    }
}
