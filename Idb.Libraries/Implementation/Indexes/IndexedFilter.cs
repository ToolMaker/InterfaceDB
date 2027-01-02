// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;

namespace InterfaceDB.Engine.Indexes;

// Validate the whole predicate, including residuals and both branches of a boolean
// expression, before planning. An index on one term cannot authorize another term.
internal static class IndexedFilter<TContract, T> where T : TContract
{
    private static readonly ConditionalWeakTable<Expression<Func<T, bool>>, object> Validated = new();
    private static readonly object Valid = new();
    private static readonly Lazy<Path> Root = new(BuildPaths);

    internal static void Validate(Expression<Func<T, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        if (predicate.Body is ConstantExpression) return;
        // Expression trees are immutable. Cache by identity, never by expression text
        // or captured values; a query must not keep a closure alive.
        Validated.GetValue(predicate, static expression =>
        {
            new Validator(expression.Parameters[0]).Visit(expression.Body);
            return Valid;
        });
    }

    // An authorized projection needs only the top-level members used by the predicate.
    internal static HashSet<string> ReferencedMembers(Expression<Func<T, bool>>? predicate)
    {
        var members = new HashSet<string>(StringComparer.Ordinal);
        if (predicate is not null) new Validator(predicate.Parameters[0], members).Visit(predicate.Body);
        return members;
    }

    // Only structural paths may be reused. Authorization always runs for the current caller.
    private static readonly ConditionalWeakTable<Expression<Func<T, bool>>, string[]> Paths = new();
    internal static string[] ReferencedPaths(Expression<Func<T, bool>> predicate)
        => predicate.Body is ConstantExpression ? [] : Paths.GetValue(predicate, static expression =>
        {
            var paths = new HashSet<string>(StringComparer.Ordinal);
            new Validator(expression.Parameters[0], paths: paths).Visit(expression.Body);
            return paths.ToArray();
        });

    private sealed class Path
    {
        internal Dictionary<MemberInfo, Path>? Members;
        internal string? Name;
        internal bool Indexed => Name is not null;
    }

    private static Path BuildPaths()
    {
        var root = new Path();
        foreach (var definition in SearchIndexDiscovery.Discover(typeof(T)))
            if ((definition.Mode & SearchIndexMode.All) != 0) Add(definition.Accessors, definition.Accessors[0]);

        // An implementation need not repeat the contract attributes. Never
        // authorize an unrelated (or hidden) member on the basis of its name.
        if (typeof(TContract) != typeof(T) && typeof(TContract).IsInterface)
        {
            foreach (var definition in SearchIndexDiscovery.Discover(typeof(TContract)))
            {
                if ((definition.Mode & SearchIndexMode.All) == 0 || definition.Accessors[0] is not PropertyInfo property) continue;
                Add(definition.Accessors, property);
                if (typeof(T).IsInterface) continue;
                var map = typeof(T).GetInterfaceMap(property.DeclaringType!);
                int index = Array.IndexOf(map.InterfaceMethods, property.GetMethod);
                if (index < 0) continue;
                var getter = map.TargetMethods[index];
                var mapped = typeof(T).GetProperties(BindingFlags.Instance | BindingFlags.Public)
                    .FirstOrDefault(p => p.GetMethod == getter);
                if (mapped is not null && !mapped.IsDefined(typeof(NotSearchIndexedAttribute))
                    && !mapped.IsDefined(typeof(EncryptedStorageFieldAttribute)))
                    Add(definition.Accessors, mapped);
            }
        }
        return root;

        void Add(IReadOnlyList<MemberInfo> members, MemberInfo first)
        {
            var current = root;
            for (int i = 0; i < members.Count; i++)
            {
                var member = i == 0 ? first : members[i];
                var children = current.Members ??= new();
                if (!children.TryGetValue(member, out var next)) children.Add(member, next = new());
                current = next;
            }
            current.Name = members.Count == 1 ? first.Name : string.Join(".", members.Select(m => m.Name));
        }
    }

    private sealed class Validator(ParameterExpression row, HashSet<string>? members = null, HashSet<string>? paths = null) : ExpressionVisitor
    {
        private static readonly Path Missing = new();

        protected override Expression VisitMember(MemberExpression node)
        {
            var path = Resolve(node);
            if (path is null) return base.VisitMember(node);
            if (!path.Indexed)
                throw new ArgumentException(
                    $"Property '{Name(node)}' is not defined as a filter index on '{typeof(T).Name}'. " +
                    "Declare [SearchIndex] or apply Where to the returned rows on the client.", "predicate");
            paths?.Add(path.Name!);
            return node;
        }

        private Path? Resolve(Expression? expression)
        {
            // Match the actual getter/field, never just a name on a cast or a shadowed member.
            if (expression == row) return Root.Value;
            if (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs, Method: null } cast)
                return Resolve(cast.Operand);
            if (expression is not MemberExpression member) return null;
            var parent = Resolve(member.Expression);
            // Operations on a scalar (e.g. string.Length or Nullable.Value) read
            // only that indexed value. A complex parent is not itself a scalar.
            if (parent is null || parent.Indexed) return parent;
            if (parent == Root.Value) members?.Add(member.Member.Name);
            return parent.Members?.GetValueOrDefault(member.Member) ?? Missing;
        }

        private static string Name(MemberExpression member)
            => member.Expression is MemberExpression parent
                ? Name(parent) + "." + member.Member.Name : member.Member.Name;

        protected override Expression VisitParameter(ParameterExpression node)
            => node != row ? node : throw OpaqueFilter();

        protected override Expression VisitExtension(Expression node) => throw OpaqueFilter();

        private static ArgumentException OpaqueFilter() => new(
            "A repository filter must read indexed properties directly. " +
            "Apply predicates that need the whole object to the returned rows with Where on the client.", "predicate");
    }
}
