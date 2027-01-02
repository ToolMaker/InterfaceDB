// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using global::ProtoBuf.Meta;

namespace InterfaceDB.Serialization.Protobuf;

/// <summary>Declare explicit stable type IDs and field numbers without exposing the underlying model
/// to application or repository code. Build the schema at registration time.</summary>
public sealed class ProtobufSchema<TContract> where TContract : class, IStoredContract<TContract>
{
    private readonly Dictionary<string, (Type Type, (int Number, string Member)[] Fields)> _mappings = new(StringComparer.Ordinal);

    public ProtobufSchema<TContract> Map<TRecord>(string id, params ReadOnlySpan<(int Number, string Member)> fields)
        where TRecord : class, TContract
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (typeof(TRecord).IsAbstract || _mappings.Values.Any(m => m.Type == typeof(TRecord)))
            throw new ArgumentException("A concrete implementation can have only one stored type ID.", nameof(id));
        var numbers = new HashSet<int>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (number, member) in fields)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(member);
            if (number is <= 0 or > 536870911 or (>= 19000 and <= 19999) || !numbers.Add(number) || !names.Add(member))
                throw new ArgumentException("Provide a distinct valid field number and member for each mapping.", nameof(fields));
        }
        _mappings.Add(id, (typeof(TRecord), fields.ToArray()));
        return this;
    }

    /// <summary>Compile a private, frozen model. A later change to this builder cannot affect a live registration.</summary>
    public ProtobufObjectSerializer<TContract> Build(int maximumPayloadBytes = 4 * 1024 * 1024, int maximumDepth = 64,
        bool supportsRetainedIndexValues = false)
    {
        var model = RuntimeTypeModel.Create();
        var ids = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var (id, mapping) in _mappings)
        {
            var record = model.Add(mapping.Type, false);
            foreach (var (number, member) in mapping.Fields) record.Add(number, member);
            ids.Add(id, mapping.Type);
        }

        return new ProtobufObjectSerializer<TContract>(model, ids, maximumPayloadBytes, maximumDepth)
        {
            SupportsRetainedIndexValues = supportsRetainedIndexValues,
            ScalarMappings = _mappings.Values.ToDictionary(m => m.Type, m => m.Fields.OrderBy(f => f.Number).ToArray())
        };
    }
}
