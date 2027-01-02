// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Serialization;

/// <summary>Private, non-public string frames carried next to the public ciphertext table.</summary>
internal interface IStorageStringFrames : IDictionary<string, EncryptedFieldValue>
{
    Dictionary<string, byte[]> Strings { get; }
}

/// <summary>
/// Keeps unencrypted string frames separate from the public ciphertext dictionary.
/// On disk they share the envelope's existing length-delimited field table, in a
/// reserved namespace which cannot be the name of a C# contract property.
/// </summary>
internal sealed class StorageFieldMap : Dictionary<string, EncryptedFieldValue>, IStorageStringFrames
{
    private const string Prefix = "$idb.string/1/";
    internal const string ProtectedString = "$idb.protected-string/1";
    private const string RawString = "$idb.raw-string/1";
    public Dictionary<string, byte[]> Strings { get; } = new(StringComparer.Ordinal);

    internal StorageFieldMap(IDictionary<string, EncryptedFieldValue> encrypted)
        : base(encrypted, StringComparer.Ordinal) { }

    internal static bool HasValues(IDictionary<string, EncryptedFieldValue>? fields)
        => fields is not { Count: 0 } or IStorageStringFrames { Strings.Count: > 0 };

    internal static IDictionary<string, EncryptedFieldValue> Copy(IDictionary<string, EncryptedFieldValue> fields)
    {
        if (fields is not IStorageStringFrames source) return new Dictionary<string, EncryptedFieldValue>(fields, StringComparer.Ordinal);
        var result = new StorageFieldMap(source);
        // Private frames are immutable. No public mutable byte buffer is borrowed.
        foreach (var (name, bytes) in source.Strings) result.Strings.Add(name, bytes);
        return result;
    }

    // IDB6 preserves a nil field table separately from an empty map.
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(fields))]
    internal static IDictionary<string, EncryptedFieldValue>? ForWire(IDictionary<string, EncryptedFieldValue>? fields, bool copyFrames = false)
    {
        Dictionary<string, EncryptedFieldValue>? wire = null;
        if (fields is IStorageStringFrames { Strings.Count: > 0 } map)
        {
            wire = new Dictionary<string, EncryptedFieldValue>(map, StringComparer.Ordinal);
            foreach (var (name, bytes) in map.Strings)
                wire.Add(Prefix + name, new() { PropertyTypeName = RawString, Ciphertext = copyFrames ? bytes.ToArray() : bytes });
        }
        // The built-in synchronous writers need a read-only view of the bytes.
        // Give them a temporary header so serialization never requests mutable access
        // to a shared field. Public exports must not receive this private view.
        if (!copyFrames && fields is { Count: > 0 })
        {
            foreach (var (name, field) in fields)
            {
                if (field?.SharedBuffer is not { } shared) continue;
                wire ??= new Dictionary<string, EncryptedFieldValue>(fields, StringComparer.Ordinal);
                wire[name] = new() { ProfileName = field.ProfileName, PropertyTypeName = field.PropertyTypeName, Ciphertext = shared };
            }
        }
        return wire ?? fields;
    }

    internal static IDictionary<string, EncryptedFieldValue> FromWire(IDictionary<string, EncryptedFieldValue> fields,
        bool copyFrames = false, bool ownsDecodedBuffers = false)
    {
        if (fields is not { Count: > 0 }) return fields;
        StorageFieldMap? result = null;
        foreach (var (key, field) in fields)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal))
            {
                if (ownsDecodedBuffers) field?.OwnBuffer();
                continue;
            }
            var name = key[Prefix.Length..];
            if (name.Length == 0 || fields.ContainsKey(name) ||
                field is not { PropertyTypeName: RawString, ProfileName.Length: 0, Ciphertext.Length: > 0 })
                throw new InvalidDataException("Invalid stored string field.");
            result ??= new StorageFieldMap(fields);
            result.Remove(key);
            result.Strings.Add(name, copyFrames ? field.Ciphertext.ToArray() : field.Ciphertext);
        }
        return result ?? fields;
    }
}
