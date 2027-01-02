// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Engine.Indexes;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace InterfaceDB.Repositories.Relationships;

// A retry must use the same input values. Do not invoke arbitrary delegate bodies, operators,
// statics, property getters on captured objects or other application code while planning.
internal static class RelationshipPredicate
{
    internal static Expression<Func<T, bool>> And<T>(Expression<Func<T, bool>>? left, Expression<Func<T, bool>> right)
    {
        SearchIndexMetadata.ValidateFilter<T, T>(right);
        if (left is null) return right;
        var body = new Replace(right.Parameters[0], left.Parameters[0]).Visit(right.Body);
        return Expression.Lambda<Func<T, bool>>(Expression.AndAlso(left.Body, body), left.Parameters);
    }

    internal static Expression<Func<T, bool>>? Freeze<T>(Expression<Func<T, bool>>? expression)
    {
        if (expression is null) return null;
        SearchIndexMetadata.ValidateFilter<T, T>(expression);
        var body = new Validate(expression.Parameters[0]).Visit(expression.Body);
        return expression.Update(body!, expression.Parameters);
    }

    private sealed class Replace(ParameterExpression original, ParameterExpression replacement) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == original ? replacement : node;
    }

    internal static bool IsScalar(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsEnum || type.IsPrimitive || type == typeof(string) || type == typeof(Guid)
            || type == typeof(decimal) || type == typeof(DateTime) || type == typeof(DateTimeOffset)
            || type == typeof(DateOnly) || type == typeof(TimeOnly) || type == typeof(TimeSpan);
    }

    private sealed class Validate(ParameterExpression parameter) : ExpressionVisitor
    {
        private int _remaining = 128;
        private readonly Dictionary<FieldInfo, Dictionary<object, Expression>> _captures = new();

        public override Expression? Visit(Expression? node)
        {
            if (node is null) return null;
            if (--_remaining < 0 || !IsScalar(node.Type)) throw Unsupported();
            return node switch
            {
                ConstantExpression => node,
                MemberExpression { Member: PropertyInfo property } member when member.Expression == parameter
                    => Check(property, member),
                MemberExpression { Expression: ConstantExpression { Value: { } closure }, Member: FieldInfo field }
                    when !field.IsStatic && closure.GetType().IsDefined(typeof(CompilerGeneratedAttribute))
                    => Capture(closure, field),
                BinaryExpression binary when SupportedOperator(binary) => base.VisitBinary(binary),
                UnaryExpression { NodeType: ExpressionType.Not, Method: null } unary when unary.Type == typeof(bool)
                    => base.VisitUnary(unary),
                UnaryExpression { NodeType: ExpressionType.Convert, Method: null } conversion
                    when SafeConversion(conversion) => base.VisitUnary(conversion),
                _ => throw Unsupported()
            };
        }

        private static bool SupportedOperator(BinaryExpression expression)
        {
            var expected = expression.NodeType switch
            {
                ExpressionType.AndAlso or ExpressionType.OrElse => string.Empty,
                ExpressionType.Equal => "op_Equality",
                ExpressionType.NotEqual => "op_Inequality",
                ExpressionType.LessThan => "op_LessThan",
                ExpressionType.LessThanOrEqual => "op_LessThanOrEqual",
                ExpressionType.GreaterThan => "op_GreaterThan",
                ExpressionType.GreaterThanOrEqual => "op_GreaterThanOrEqual",
                _ => null
            };
            return expected is not null && (expression.Method is null
                || expression.Method is { IsSpecialName: true, DeclaringType: { } type }
                    && IsScalar(type) && expression.Method.Name == expected);
        }

        private Expression Capture(object closure, FieldInfo field)
        {
            if (!_captures.TryGetValue(field, out var captures))
                _captures[field] = captures = new(ReferenceEqualityComparer.Instance);
            if (captures.TryGetValue(closure, out var value)) return value;
            var raw = field.GetValue(closure);
            return captures[closure] = raw is not null && Nullable.GetUnderlyingType(field.FieldType) is not null
                ? Expression.Convert(Expression.Constant(raw), field.FieldType)
                : Expression.Constant(raw, field.FieldType);
        }

        private Expression Check(PropertyInfo property, Expression node)
        {
            RelationshipPath.ValidateProperty(parameter.Type, property);
            return node;
        }

        private static bool SafeConversion(UnaryExpression conversion)
        {
            var source = Nullable.GetUnderlyingType(conversion.Operand.Type) ?? conversion.Operand.Type;
            var target = Nullable.GetUnderlyingType(conversion.Type) ?? conversion.Type;
            if (Nullable.GetUnderlyingType(conversion.Operand.Type) is not null && target == conversion.Type) return false;
            return source == target || source.IsEnum && Enum.GetUnderlyingType(source) == target
                || target == typeof(int) && (source == typeof(short) || source == typeof(byte)
                    || source == typeof(ushort) || source == typeof(sbyte) || source == typeof(char))
                || target == typeof(long) && source == typeof(int);
        }

        private static NotSupportedException Unsupported() =>
            new("Use simple scalar contract comparisons, constants, captured local values and Boolean combinations in linked filters.");
    }
}
