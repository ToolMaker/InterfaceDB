// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Serialization;

/// <summary>
/// Encrypted value stored inside an envelope for a field marked with EncryptedStorageFieldAttribute.
/// </summary>
public sealed class EncryptedFieldValue
{
    public string ProfileName { get; set; } = string.Empty;

    public string PropertyTypeName { get; set; } = string.Empty;

    private byte[] _ciphertext = [];
    private byte[]? _shared;

    // Only a freshly allocated or already private buffer can be shared. Once the
    // public getter hands out writable memory, later captures must copy it.
    internal void OwnBuffer() => _shared = _ciphertext;
    internal byte[]? SharedBuffer => Volatile.Read(ref _shared);
    internal int CiphertextLength => _ciphertext?.Length ?? 0;
    internal byte[] CaptureCiphertext() => SharedBuffer ?? _ciphertext.ToArray();

    public byte[] Ciphertext
    {
        get
        {
            var decoded = SharedBuffer;
            if (decoded is null) return _ciphertext;
            var writable = decoded.ToArray();
            var previous = Interlocked.CompareExchange(ref _ciphertext, writable, decoded);
            Volatile.Write(ref _shared, null);
            return ReferenceEquals(previous, decoded) ? writable : previous;
        }
        set
        {
            _ciphertext = value;
            Volatile.Write(ref _shared, null);
        }
    }
}
