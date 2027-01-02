// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.Binary;

namespace InterfaceDB.Networking.Tcp.Search;

/// <summary>Bind only to server-owned fields and fixed framework operators. No client
/// type, executable expression, method name or LINQ provider is loaded from the wire.</summary>
internal sealed class TcpQueryValidator<T>(IReadOnlyDictionary<string, TcpSearchField> fields,
    bool projected = false, bool collectFields = false) : ITcpQueryValidator<T>, ISequenceDecoder<ServerSearch<T>>
{
    public ServerSearch<T> Read(ReadOnlyMemory<byte> payload)
    {
        try
        {
            if (payload.Length is 0 or > TcpSearchProtocol.MaximumBytes) throw Invalid();
            return SerializerRegistration.Sequences.Read<TcpQueryValidator<T>, ServerSearch<T>>(payload, this);
        }
        catch (Exception ex) when (SerializerRegistration.Sequences.IsMalformed(ex) || ex is ArgumentException or InvalidOperationException
            or EndOfStreamException or FormatException or OverflowException)
        {
            throw Invalid();
        }
    }

    public ServerSearch<T> Decode<TReader>(ref TReader reader) where TReader : ISequenceReader, allows ref struct
    {
        if (reader.ReadArrayHeader() != 6 || reader.ReadInt32() != TcpSearchProtocol.Version) throw Invalid();
        var first = reader.ReadBoolean();
        var bounds = new SearchBounds(reader.ReadInt32(), reader.ReadInt64(), reader.ReadInt32());
        if (bounds.Records < 1 || bounds.Bytes < 16 || bounds.ObjectBytes < 1) throw Invalid();
        var parameter = Expression.Parameter(typeof(T));
        int nodes = 0;
        HashSet<string>? receivers = null;
        Dictionary<string, SearchIndexMode>? selected = projected || collectFields ? new(StringComparer.Ordinal) : null;
        var body = ReadNode(ref reader, parameter, 1, ref nodes, ref receivers, selected);
        if (!reader.End) throw Invalid();
        return new(Expression.Lambda<Func<T, bool>>(body, parameter), first, bounds, receivers,
            projected ? ProjectedIndexes(selected!) : null)
        {
            AccessFields = collectFields ? selected!.Keys.ToArray() : null
        };
    }

    private Expression ReadNode<TReader>(ref TReader reader, ParameterExpression parameter, int depth, ref int nodes,
        ref HashSet<string>? receivers, Dictionary<string, SearchIndexMode>? selected)
        where TReader : ISequenceReader, allows ref struct
    {
        if (depth > TcpSearchProtocol.MaximumDepth || ++nodes > TcpSearchProtocol.MaximumNodes) throw Invalid();
        int length = reader.ReadArrayHeader();
        var op = (SearchOp)reader.ReadByte();
        var stamped = op is SearchOp.CulturePrefix or SearchOp.CultureSuffix;
        if (length != (stamped ? 4 : 3)) throw Invalid();
        if (op is SearchOp.And or SearchOp.Or)
        {
            var left = ReadNode(ref reader, parameter, depth + 1, ref nodes, ref receivers, selected);
            var right = ReadNode(ref reader, parameter, depth + 1, ref nodes, ref receivers, selected);
            return op == SearchOp.And ? Expression.AndAlso(left, right) : Expression.OrElse(left, right);
        }
        var name = ReadString(ref reader);
        var text = reader.TryReadNil() ? null : ReadString(ref reader);
        if (stamped && ReadString(ref reader) != SearchScalar.CultureStamp())
            throw new SearchSemanticsMismatchException();
        if (!fields.TryGetValue(name, out var field) || !field.Allows(op)) throw Invalid();
        if (selected is not null) selected[name] = selected.GetValueOrDefault(name) | RequiredMode(op);
        Expression property = Expression.Property(parameter, field.Property);
        if (text is null)
        {
            if (!field.AcceptsNull || op is not (SearchOp.Equal or SearchOp.NotEqual)) throw Invalid();
            return Expression.MakeBinary(op == SearchOp.Equal ? ExpressionType.Equal : ExpressionType.NotEqual,
                property, Expression.Constant(null, property.Type));
        }
        var scalar = field.Definition.ValueType;
        var value = SearchScalar.Parse(scalar, text);
        if (value is DateTime { Kind: DateTimeKind.Local } || SearchScalar.Format(value) != text) throw Invalid();
        Expression constant = Expression.Constant(value, scalar);
        if (op == SearchOp.InstanceEquals)
        {
            // The equality index is equivalent only when every receiver is non-null.
            (receivers ??= new(StringComparer.Ordinal)).Add(name);
            return Expression.Equal(property, constant);
        }
        if (stamped || op is SearchOp.Prefix or SearchOp.Suffix or SearchOp.Contains)
        {
            if (property.Type != typeof(string)) throw Invalid();
            var method = op switch
            {
                SearchOp.Prefix or SearchOp.CulturePrefix => nameof(string.StartsWith),
                SearchOp.Suffix or SearchOp.CultureSuffix => nameof(string.EndsWith),
                _ => nameof(string.Contains)
            };
            return stamped ? Expression.Call(property, method, null, constant)
                : Expression.Call(property, method, null, constant, Expression.Constant(StringComparison.Ordinal));
        }
        // Rebuild integral promotion and lifted comparisons from the declared
        // field type. A caller cannot supply a conversion or a CLR type.
        var comparisonType = scalar == typeof(char) || scalar == typeof(byte) || scalar == typeof(sbyte)
            || scalar == typeof(short) || scalar == typeof(ushort) ? typeof(int) : scalar;
        if (Nullable.GetUnderlyingType(property.Type) is not null)
            comparisonType = typeof(Nullable<>).MakeGenericType(comparisonType);
        if (property.Type != comparisonType) property = Expression.Convert(property, comparisonType);
        if (constant.Type != comparisonType) constant = Expression.Convert(constant, comparisonType);
        return Expression.MakeBinary(op switch
        {
            SearchOp.Equal => ExpressionType.Equal,
            SearchOp.NotEqual => ExpressionType.NotEqual,
            SearchOp.Less => ExpressionType.LessThan,
            SearchOp.LessOrEqual => ExpressionType.LessThanOrEqual,
            SearchOp.Greater => ExpressionType.GreaterThan,
            SearchOp.GreaterOrEqual => ExpressionType.GreaterThanOrEqual,
            _ => throw Invalid()
        }, property, constant);
    }

    // Only the trusted contract supplies getters and index features. Keep a scalar
    // slot even when an operator needs a recheck (null guards, !=, culture or a
    // missing index direction). Equality can also use a range-only index.
    private SearchIndexDefinition[] ProjectedIndexes(Dictionary<string, SearchIndexMode> selected)
    {
        var indexes = new SearchIndexDefinition[selected.Count];
        int i = 0;
        foreach (var (name, requested) in selected)
        {
            var field = fields[name].Definition;
            var required = requested;
            if ((required & SearchIndexMode.Exact) != 0 && (field.Mode & SearchIndexMode.Exact) == 0)
                required |= SearchIndexMode.Range;
            var available = field.Mode & required;
            indexes[i++] = available == 0 || available == field.Mode ? field : field with { Mode = available };
        }
        return indexes;
    }

    private static SearchIndexMode RequiredMode(SearchOp op) => op switch
    {
        SearchOp.Equal or SearchOp.InstanceEquals => SearchIndexMode.Exact,
        SearchOp.Less or SearchOp.LessOrEqual or SearchOp.Greater or SearchOp.GreaterOrEqual => SearchIndexMode.Range,
        SearchOp.Prefix => SearchIndexMode.Prefix,
        SearchOp.Suffix => SearchIndexMode.Suffix,
        SearchOp.Contains => SearchIndexMode.Contains,
        _ => SearchIndexMode.Default
    };

    private static string ReadString<TReader>(ref TReader reader)
        where TReader : ISequenceReader, allows ref struct
    {
        if (reader.ReadStringSequence() is not { } bytes || bytes.Length > TcpSearchProtocol.MaximumTextBytes)
            throw Invalid();
        return bytes.IsSingleSegment ? TcpSearchProtocol.Utf8.GetString(bytes.FirstSpan)
            : TcpSearchProtocol.Utf8.GetString(bytes.ToArray());
    }

    private static RemoteStoreException Invalid() => new(RemoteErrorCode.InvalidRequest, "Invalid indexed search.");
}

internal sealed class SearchSemanticsMismatchException : Exception;
