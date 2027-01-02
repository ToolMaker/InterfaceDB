// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using InterfaceDB.Engine.Queries;

namespace InterfaceDB.Engine.Indexes;

// Only the expression shape and compiled accessor may be reused. Always read
// captured values again. No stored objects, query result or access decision
// is cached here, and an expression can be collected with its caller.
internal static class SearchIndexExpressions
{
    private static readonly ConditionalWeakTable<Expression, Func<object?>> ConstantEvaluators = new();
    private static readonly ConditionalWeakTable<Expression, MemberPath> MemberPaths = new();
    private sealed record MemberPath(string Path);

    internal static bool TryReadOrdinalStringSearch(
        MethodCallExpression call,
        out string path,
        out SearchComparisonOperator comparisonOperator,
        out string searchText)
    {
        path = string.Empty;
        comparisonOperator = default;
        searchText = string.Empty;
        if (call.Method.DeclaringType != typeof(string)
            || call.Object is null
            || !TryReadMemberPath(call.Object, out path))
        {
            return false;
        }

        comparisonOperator = call.Method.Name switch
        {
            nameof(string.StartsWith) => SearchComparisonOperator.StartsWith,
            nameof(string.EndsWith) => SearchComparisonOperator.EndsWith,
            nameof(string.Contains) => SearchComparisonOperator.Contains,
            _ => default
        };
        if (call.Method.Name is not nameof(string.StartsWith)
            and not nameof(string.EndsWith)
            and not nameof(string.Contains))
        {
            return false;
        }

        if (call.Arguments.Count == 1)
        {
            if (comparisonOperator is not SearchComparisonOperator.Contains
                || !TryReadConstant(call.Arguments[0], out var argument)
                || argument is not string ordinalContainsText)
            {
                return false;
            }

            searchText = ordinalContainsText;
            return true;
        }

        if (call.Arguments.Count != 2
            || !TryReadConstant(call.Arguments[1], out var comparison)
            || comparison is not StringComparison.Ordinal
            || !TryReadConstant(call.Arguments[0], out var searchValue)
            || searchValue is not string ordinalText)
        {
            return false;
        }

        searchText = ordinalText;
        return true;
    }

    internal static void Flatten(
        Expression expression,
        ExpressionType nodeType,
        ICollection<Expression> output)
    {
        expression = StripConvert(expression);
        if (expression is BinaryExpression binary && binary.NodeType == nodeType)
        {
            Flatten(binary.Left, nodeType, output);
            Flatten(binary.Right, nodeType, output);
            return;
        }

        output.Add(expression);
    }

    internal static bool TryMapRangeOperator(
        ExpressionType nodeType,
        out SearchComparisonOperator comparisonOperator)
    {
        comparisonOperator = nodeType switch
        {
            ExpressionType.GreaterThan => SearchComparisonOperator.GreaterThan,
            ExpressionType.GreaterThanOrEqual => SearchComparisonOperator.GreaterThanOrEqual,
            ExpressionType.LessThan => SearchComparisonOperator.LessThan,
            ExpressionType.LessThanOrEqual => SearchComparisonOperator.LessThanOrEqual,
            _ => default
        };
        return nodeType is ExpressionType.GreaterThan
            or ExpressionType.GreaterThanOrEqual
            or ExpressionType.LessThan
            or ExpressionType.LessThanOrEqual;
    }

    internal static bool IsLowerBound(SearchComparisonOperator comparisonOperator)
        => comparisonOperator is SearchComparisonOperator.GreaterThan
            or SearchComparisonOperator.GreaterThanOrEqual;

    internal static SearchComparisonOperator Reverse(SearchComparisonOperator comparisonOperator)
        => comparisonOperator switch
        {
            SearchComparisonOperator.GreaterThan => SearchComparisonOperator.LessThan,
            SearchComparisonOperator.GreaterThanOrEqual => SearchComparisonOperator.LessThanOrEqual,
            SearchComparisonOperator.LessThan => SearchComparisonOperator.GreaterThan,
            SearchComparisonOperator.LessThanOrEqual => SearchComparisonOperator.GreaterThanOrEqual,
            _ => comparisonOperator
        };

    internal static string? ReadMemberPath(Expression expression)
        => TryReadMemberPath(expression, out var path) ? path : null;

    internal static bool TryReadMemberPath(Expression expression, out string path)
    {
        var memberPath = MemberPaths.GetValue(expression, static candidate => ReadMemberPathCore(candidate));
        path = memberPath.Path;
        return path.Length != 0;
    }

    private static MemberPath ReadMemberPathCore(Expression expression)
    {
        // A conversion of an indexed member can change its comparison semantics.
        // Let the compiled predicate scan when the index cannot represent that expression.
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion
            && conversion.Method is null
            && ExactNumericConversion.IsOrderPreserving(conversion.Operand.Type, conversion.Type))
        {
            expression = conversion.Operand;
        }
        if (expression is MemberExpression { Expression: ParameterExpression } direct)
            return new MemberPath(direct.Member.Name);
        var parts = new Stack<string>();
        while (expression is MemberExpression member)
        {
            parts.Push(member.Member.Name);
            if (member.Expression is null)
            {
                return new MemberPath(string.Empty);
            }

            expression = member.Expression;
        }

        if (expression is not ParameterExpression || parts.Count == 0)
        {
            return new MemberPath(string.Empty);
        }

        return new MemberPath(string.Join(".", parts));
    }

    internal static bool TryReadConstant(Expression expression, out object? value)
    {
        // Preserve numeric promotion and checked conversion on captured constants.
        if (expression is ConstantExpression constant)
        {
            value = constant.Value;
            return true;
        }

        if (expression is MemberExpression member)
            return TryEvaluateMember(member, out value);

        // A row-dependent expression cannot be a captured constant. Do not
        // compile an unbound lambda or cache the value of a mutable closure.
        if (ParameterDetector.ContainsParameter(expression))
        {
            value = null;
            return false;
        }

        try
        {
            var evaluator = ConstantEvaluators.GetValue(expression, static candidate =>
            {
                var boxed = Expression.Convert(candidate, typeof(object));
                return Expression.Lambda<Func<object?>>(boxed)
                    .Compile(preferInterpretation: !RuntimeFeature.IsDynamicCodeSupported);
            });
            value = evaluator();
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or NullReferenceException)
        {
            value = null;
            return false;
        }
    }

    private sealed class ParameterDetector : ExpressionVisitor
    {
        private bool _found;
        internal static readonly ConditionalWeakTable<Expression, ParameterDetector> Cache = new();

        public static bool ContainsParameter(Expression expression) => Cache.GetValue(expression, static candidate =>
        {
            var detector = new ParameterDetector();
            detector.Visit(candidate);
            return detector;
        })._found;

        public override Expression? Visit(Expression? node)
        {
            if (_found || node is null) return node;
            if (node is ParameterExpression) { _found = true; return node; }
            return base.Visit(node);
        }
    }

    private static bool TryEvaluateMember(MemberExpression member, out object? value)
    {
        object? instance = null;
        if (member.Expression is not null
            && (!TryReadConstant(member.Expression, out instance) || instance is null))
        {
            value = null;
            return false;
        }

        value = member.Member switch
        {
            FieldInfo field => field.GetValue(instance),
            PropertyInfo property when property.GetIndexParameters().Length == 0
                => property.GetValue(instance),
            _ => null
        };
        return member.Member is FieldInfo
            || member.Member is PropertyInfo propertyInfo
                && propertyInfo.GetIndexParameters().Length == 0;
    }

    internal static Expression StripConvert(Expression expression)
    {
        while (expression is UnaryExpression unary
               && unary.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked)
        {
            expression = unary.Operand;
        }

        return expression;
    }
}
