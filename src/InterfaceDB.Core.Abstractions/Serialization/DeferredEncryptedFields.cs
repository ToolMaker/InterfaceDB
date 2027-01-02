// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Serialization;

// A private marker preserves the distinction between an absent map and a decoded nil.
// The marker never escapes. Every caller of a given envelope sees the same owned map.
internal struct DeferredEncryptedFields
{
    private static readonly IDictionary<string, EncryptedFieldValue> Empty = new Dictionary<string, EncryptedFieldValue>();
    private IDictionary<string, EncryptedFieldValue> _fields = Empty;

    public DeferredEncryptedFields() { }

    // A decoded nil must still be encoded as nil when round-tripping old data.
    internal readonly bool HasValues => StorageFieldMap.HasValues(_fields);

    internal IDictionary<string, EncryptedFieldValue> Value
    {
        get
        {
            var current = Volatile.Read(ref _fields);
            if (!ReferenceEquals(current, Empty)) return current;
            var owned = new Dictionary<string, EncryptedFieldValue>(StringComparer.Ordinal);
            var previous = Interlocked.CompareExchange(ref _fields, owned, Empty);
            return ReferenceEquals(previous, Empty) ? owned : previous;
        }
        set => _fields = value;
    }
}
