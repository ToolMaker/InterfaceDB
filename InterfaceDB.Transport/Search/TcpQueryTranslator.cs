// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.Binary;

namespace InterfaceDB.Networking.Tcp.Search;

/// <summary>Find a necessary condition over visible indexed fields. The original
/// predicate always runs on the client. Local terms and their arguments stay there.</summary>
internal sealed class TcpQueryTranslator<T> : ITcpQueryTranslator<T>
{
    private static readonly IReadOnlyDictionary<string, TcpSearchField> Fields = TcpSearchField.Discover<T>();

    private readonly record struct Term(SearchOp Op, string? Name = null, string? Text = null);

    internal byte[]? Translate(Expression<Func<T, bool>> predicate, bool first, SearchBounds bounds, ITcpSearchFields? view)
        => Plan(predicate, first, bounds, view)?.Payload;

    public TcpSearchPlan? Plan(Expression<Func<T, bool>> predicate, bool first, SearchBounds bounds, ITcpSearchFields? view)
    {
        var terms = new List<Term>(3);
        int nodes = 0;
        var complete = Select(predicate.Body, predicate.Parameters[0], view, terms, 1, ref nodes);
        if (terms.Count == 0 || nodes > TcpSearchProtocol.MaximumNodes) return null;

        // A first candidate might fail the client-only part. Keep the original
        // page/lease protocol and perform First on the complete predicate locally.
        first &= complete;
        var buffer = new ArrayBufferWriter<byte>(128);
        SerializerRegistration.Sequences.Write(buffer, new SearchEncoder(terms, first, bounds));
        return buffer.WrittenCount <= TcpSearchProtocol.MaximumBytes
            ? new TcpSearchPlan(buffer.WrittenSpan.ToArray(), first) : null;
    }

    private readonly struct SearchEncoder(List<Term> terms, bool first, SearchBounds bounds) : ISequenceEncoder
    {
        public void Encode<TWriter>(ref TWriter writer) where TWriter : ISequenceWriter, allows ref struct
        {
            writer.WriteArrayHeader(6);
            writer.Write(TcpSearchProtocol.Version);
            writer.Write(first);
            writer.Write(bounds.Records);
            writer.Write(bounds.Bytes);
            writer.Write(bounds.ObjectBytes);
            foreach (var term in terms)
            {
                var stamped = term.Op is SearchOp.CulturePrefix or SearchOp.CultureSuffix;
                writer.WriteArrayHeader(stamped ? 4 : 3);
                writer.Write((byte)term.Op);
                if (term.Name is null) continue; // The two child nodes follow this operator.
                writer.Write(term.Name);
                if (term.Text is null) writer.WriteNil();
                else writer.Write(term.Text);
                if (stamped) writer.Write(SearchScalar.CultureStamp());
            }
        }
    }

    // Append a prefix expression. An empty subtree means "all rows are possible".
    // A conjunction can use either bound. A disjunction needs a bound on each side.
    private static bool Select(Expression node, ParameterExpression parameter, ITcpSearchFields? view,
        List<Term> terms, int depth, ref int nodes)
    {
        if (++nodes > TcpSearchProtocol.MaximumNodes || depth > TcpSearchProtocol.MaximumDepth)
        {
            nodes = TcpSearchProtocol.MaximumNodes + 1;
            return false;
        }
        if (node is BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse, Method: null } pair)
        {
            var start = terms.Count;
            var conjunction = pair.NodeType == ExpressionType.AndAlso;
            terms.Add(new(conjunction ? SearchOp.And : SearchOp.Or));
            bool left = Select(pair.Left, parameter, view, terms, depth + 1, ref nodes);
            var middle = terms.Count;
            bool right = Select(pair.Right, parameter, view, terms, depth + 1, ref nodes);
            if (middle == start + 1 || middle == terms.Count)
            {
                if (conjunction) terms.RemoveAt(start);
                else terms.RemoveRange(start, terms.Count - start);
            }
            return left && right;
        }

        SearchOp op;
        TcpSearchField? field;
        object? value;
        if (node is BinaryExpression comparison)
        {
            var reverse = !Field(comparison.Left, parameter, out field);
            if (reverse && !Field(comparison.Right, parameter, out field)) return false;
            if (comparison.Left.Type != comparison.Right.Type || comparison.IsLiftedToNull
                || !UsesStandardComparison(comparison)
                || !Constant(reverse ? comparison.Left : comparison.Right, out value)) return false;
            op = comparison.NodeType switch
            {
                ExpressionType.Equal => SearchOp.Equal,
                ExpressionType.NotEqual => SearchOp.NotEqual,
                ExpressionType.LessThan => reverse ? SearchOp.Greater : SearchOp.Less,
                ExpressionType.LessThanOrEqual => reverse ? SearchOp.GreaterOrEqual : SearchOp.LessOrEqual,
                ExpressionType.GreaterThan => reverse ? SearchOp.Less : SearchOp.Greater,
                ExpressionType.GreaterThanOrEqual => reverse ? SearchOp.LessOrEqual : SearchOp.GreaterOrEqual,
                _ => default
            };
        }
        else if (node is MethodCallExpression { Object: null, Method.Name: nameof(string.Equals) } exact
            && exact.Method.DeclaringType == typeof(string) && exact.Arguments.Count is 2 or 3
            && exact.Arguments[0].Type == typeof(string) && exact.Arguments[1].Type == typeof(string))
        {
            if (exact.Arguments.Count == 3 && (!Constant(exact.Arguments[2], out var mode) || mode is not StringComparison.Ordinal))
                return false;
            var reverse = !Field(exact.Arguments[0], parameter, out field);
            if (reverse && !Field(exact.Arguments[1], parameter, out field)
                || !Constant(exact.Arguments[reverse ? 0 : 1], out value)) return false;
            op = SearchOp.Equal;
        }
        else if (node is MethodCallExpression { Object: { } target } call && target.Type == typeof(string)
            && call.Method.DeclaringType == typeof(string)
            && Field(target, parameter, out field) && call.Arguments.Count is 1 or 2
            && call.Arguments[0].Type == typeof(string) && Constant(call.Arguments[0], out value)
            && value is string)
        {
            var culture = call.Arguments.Count == 1 && call.Method.Name is nameof(string.StartsWith) or nameof(string.EndsWith);
            if (call.Arguments.Count == 2)
            {
                if (!Constant(call.Arguments[1], out var mode)
                    || mode is not (StringComparison.Ordinal or StringComparison.CurrentCulture)) return false;
                culture = mode is StringComparison.CurrentCulture;
            }
            op = call.Method.Name switch
            {
                nameof(string.Equals) when !culture => SearchOp.InstanceEquals,
                nameof(string.StartsWith) => culture ? SearchOp.CulturePrefix : SearchOp.Prefix,
                nameof(string.EndsWith) => culture ? SearchOp.CultureSuffix : SearchOp.Suffix,
                nameof(string.Contains) when !culture => SearchOp.Contains,
                _ => default
            };
        }
        else
        {
            var operand = node is UnaryExpression { NodeType: ExpressionType.Not, Method: null } negation
                ? negation.Operand : node;
            if (operand.Type != typeof(bool) || !Field(operand, parameter, out field)) return false;
            op = SearchOp.Equal;
            value = operand == node;
        }

        if (field is null || !field.Allows(op) || view is not null && !view.IsVisible(field.Property.Name)) return false;
        string? text = null;
        if (value is null)
        {
            if (!field.AcceptsNull || op is not (SearchOp.Equal or SearchOp.NotEqual)) return false;
        }
        else
        {
            if (value.GetType().IsEnum) value = Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType()),
                System.Globalization.CultureInfo.InvariantCulture);
            if (!SearchIndexDiscovery.TryNormalize(value, field.Definition.ValueType, out var scalar)
                || scalar is DateTime { Kind: DateTimeKind.Local } || (text = SearchScalar.Format(scalar)) is null) return false;
        }
        terms.Add(new(op, field.Property.Name, text));
        return true;
    }

    // Manually built expression trees can attach a different operator to a
    // comparison, or compare string references instead of string values.
    private static bool UsesStandardComparison(BinaryExpression comparison)
    {
        if (comparison.Method is not { } method) return comparison.Left.Type != typeof(string);
        if (!method.IsSpecialName || method.DeclaringType !=
            (Nullable.GetUnderlyingType(comparison.Left.Type) ?? comparison.Left.Type)) return false;
        return comparison.NodeType switch
        {
            ExpressionType.Equal => method.Name == "op_Equality",
            ExpressionType.NotEqual => method.Name == "op_Inequality",
            ExpressionType.LessThan => method.Name == "op_LessThan",
            ExpressionType.LessThanOrEqual => method.Name == "op_LessThanOrEqual",
            ExpressionType.GreaterThan => method.Name == "op_GreaterThan",
            ExpressionType.GreaterThanOrEqual => method.Name == "op_GreaterThanOrEqual",
            _ => false
        };
    }

    private static bool Field(Expression node, ParameterExpression parameter, out TcpSearchField? field)
    {
        field = null;
        node = StripPromotion(node);
        return node is MemberExpression { Member: PropertyInfo property } member && member.Expression == parameter
            && Fields.TryGetValue(property.Name, out field) && field.Property == property;
    }

    private static Expression StripPromotion(Expression node)
    {
        while (node is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Method: null } conversion
            && (Nullable.GetUnderlyingType(node.Type) == conversion.Operand.Type
                || SearchIndexDiscovery.CanPromote(conversion.Operand.Type, conversion.Type)))
            node = conversion.Operand;
        return node;
    }

    // Do not evaluate property getters, conversions, static initializers or caller code to
    // discover parameters. A captured local is read anew when the operation executes.
    private static bool Constant(Expression node, out object? value)
        => ReadCapturedField(StripPromotion(node), 0, out value);

    // Nested lambdas can link several display classes. Read only instance fields
    // owned by the compiler-generated containers, never properties of captured objects.
    private static bool ReadCapturedField(Expression node, int depth, out object? value)
    {
        if (node is ConstantExpression literal)
        {
            value = literal.Value;
            return true;
        }
        if (depth < TcpSearchProtocol.MaximumDepth
            && node is MemberExpression { Member: FieldInfo { IsStatic: false } field, Expression: { } owner }
            && field.DeclaringType is { } type && type.IsDefined(typeof(CompilerGeneratedAttribute), false)
            && ReadCapturedField(owner, depth + 1, out var closure) && closure?.GetType() == type)
        {
            value = field.GetValue(closure);
            return true;
        }
        value = null;
        return false;
    }
}
