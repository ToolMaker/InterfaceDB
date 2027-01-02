// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Repositories;

// Keep literal data out of plan keys and diagnostic strings. Length framing separates
// adjacent values and raw UTF-16 preserves ordinal comparison, even for unpaired surrogates.
internal sealed class QueryFingerprint
{
    private readonly StringBuilder _text = new();
    private int _shapeLength = -1;

    // A recovery or router retry uses the same captured arguments. Replace the
    // provider-specific suffix instead of appending it to the previous plan.
    internal void BeginPlan()
    {
        if (_shapeLength < 0) _shapeLength = _text.Length;
        else _text.Length = _shapeLength;
    }

    internal void Add(string? value) => _text.Append(value?.Length ?? -1).Append('#').Append(value);
    internal void Add(int value) => _text.Append(value).Append(':');
    // Plans and bookmarks are process-local. A compact identity avoids serializing a
    // long assembly name per expression node and keeps separate load contexts distinct.
    private sealed record TypeId(long Value);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, TypeId> Types = new();
    private static long _nextType;
    internal void Add(Type type) => _text.Append('T').Append(Types.GetValue(type,
        static _ => new TypeId(Interlocked.Increment(ref _nextType))).Value).Append(':');
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, TypeId> Providers = new();
    // Independently configured planners of the same class can set different limits.
    internal void Provider(object provider, string version)
    {
        _text.Append('P').Append(Providers.GetValue(provider,
            static _ => new TypeId(Interlocked.Increment(ref _nextType))).Value).Append(':');
        Add(version);
    }
    internal void Member(MemberInfo member)
    {
        Add(member.DeclaringType!);
        Add(member.Module.ModuleVersionId.ToString("N"));
        Add(member.MetadataToken);
    }

    internal void Value(object? value)
    {
        if (value is null) { Add((string?)null); return; }
        Add(value.GetType());
        Add(value switch
        {
            string s => s,
            DateTime d => d.ToBinary().ToString(CultureInfo.InvariantCulture),
            DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
            TimeSpan d => d.Ticks.ToString(CultureInfo.InvariantCulture),
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            float f => f.ToString("R", CultureInfo.InvariantCulture),
            Enum e => e.ToString("D"),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)
        });
    }

    internal string Digest() => Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(_text.ToString().AsSpan())));
    internal static string Hash(params string?[] values)
    {
        var key = new QueryFingerprint();
        foreach (var value in values) key.Add(value);
        return key.Digest();
    }
}

internal sealed class QueryArguments(bool direct) : ExpressionVisitor
{
    internal QueryFingerprint? Shape { get; } = direct ? null : new();
    internal QueryFingerprint? Values { get; } = direct ? null : new();
    private readonly Dictionary<(object Target, FieldInfo Field), object?> _captures = new(new CaptureComparer());
    private int _nodes;

    // Reference comparison avoids calling equality code on a closure owner.
    private sealed class CaptureComparer : IEqualityComparer<(object Target, FieldInfo Field)>
    {
        public bool Equals((object Target, FieldInfo Field) x, (object Target, FieldInfo Field) y) =>
            ReferenceEquals(x.Target, y.Target) && x.Field == y.Field;
        public int GetHashCode((object Target, FieldInfo Field) pair) =>
            HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(pair.Target), pair.Field);
    }

    internal Expression<Func<T, bool>> Bind<T>(Expression<Func<T, bool>> expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return expression.Update(Visit(expression.Body)!, expression.Parameters);
    }

    public override Expression? Visit(Expression? node)
    {
        if (node is null) return null;
        if (++_nodes > 512) throw new ArgumentException("The query expression exceeds 512 nodes.");
        if (node is MemberExpression { Member: FieldInfo } field && TryCapture(field, out var value))
        {
            if (value is not null && Nullable.GetUnderlyingType(field.Type) is { } inner)
                node = Expression.Convert(Expression.Constant(value, inner), field.Type);
            else node = Expression.Constant(value, field.Type);
        }
        Shape?.Add((int)node.NodeType);
        Shape?.Add(node.Type);
        switch (node)
        {
            case BinaryExpression b when b.NodeType is ExpressionType.AndAlso or ExpressionType.OrElse or
                ExpressionType.And or ExpressionType.Or or ExpressionType.ExclusiveOr or ExpressionType.Equal or
                ExpressionType.NotEqual or ExpressionType.LessThan or ExpressionType.LessThanOrEqual or
                ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual:
                if (b.Method is not null) CheckOperator(b.Method);
                break;
            case UnaryExpression u when u.NodeType is ExpressionType.Not or ExpressionType.Convert or ExpressionType.ConvertChecked:
                if (u.Method is not null) CheckOperator(u.Method);
                break;
            case MemberExpression member when member.Expression is not null:
                if (member.Expression is not MemberExpression and not ParameterExpression)
                    throw Unsupported();
                Shape?.Member(member.Member);
                break;
            case MethodCallExpression call when call.Method.DeclaringType == typeof(SearchMarkers) ||
                (call.Method.DeclaringType == typeof(string) && call.Method.Name is nameof(string.Contains)
                    or nameof(string.StartsWith) or nameof(string.EndsWith) or nameof(string.Equals)):
                Shape?.Member(call.Method);
                break;
            case ConstantExpression constant:
                if (!Scalar(constant.Type) || constant.Value is string { Length: > 1_048_576 })
                    throw Unsupported();
                Values?.Value(constant.Value);
                break;
            case ParameterExpression: break;
            default: throw Unsupported();
        }
        return base.Visit(node);
    }

    private void CheckOperator(MethodInfo method)
    {
        if (!method.IsSpecialName || !Scalar(method.DeclaringType!)) throw Unsupported();
        Shape?.Member(method);
    }

    private bool TryCapture(MemberExpression expression, out object? value)
    {
        value = null;
        if (expression.Member is not FieldInfo field) return false;
        object? owner;
        if (expression.Expression is ConstantExpression constant) owner = constant.Value;
        else if (expression.Expression is MemberExpression inner && TryCapture(inner, out var captured)) owner = captured;
        else return false;
        if (owner is null) throw Unsupported();
        if (!_captures.TryGetValue((owner, field), out value))
            _captures.Add((owner, field), value = field.GetValue(owner));
        return true;
    }

    private static bool Scalar(Type type)
    {
        var actual = Nullable.GetUnderlyingType(type) ?? type;
        return actual.IsEnum || actual.IsPrimitive || actual == typeof(string) || actual == typeof(Guid)
            || actual == typeof(DateTime) || actual == typeof(DateTimeOffset) || actual == typeof(TimeSpan)
            || actual == typeof(decimal);
    }

    private static NotSupportedException Unsupported() => new(
        "Use indexed scalar comparisons, captured scalar fields and supported search markers in a database query.");
}
