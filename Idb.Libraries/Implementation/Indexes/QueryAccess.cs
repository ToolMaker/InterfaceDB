// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB


using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;

namespace InterfaceDB.Engine.Indexes;

internal static class QueryAccess<T> where T : class
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Filter<TRow>(SearchIndexServices services, Expression<Func<TRow, bool>> predicate,
        bool returnsRows = false) where TRow : T
    {
        // Keep the ordinary index path to one null check. Permission decisions are request-specific.
        if (services.Access is not { } policy) return;
        CheckPaths(policy, services.Store, typeof(TRow), IndexedFilter<T, TRow>.ReferencedPaths(predicate));
        if (returnsRows && policy is IPropertyAccessPolicy fields)
            Read(fields, services.Store, typeof(TRow), null, null, null);
    }

    internal static void CheckPaths(IQueryAccessPolicy policy, object? store, Type row, string[] paths,
        string? scope = null, QueryIdentity? identity = null)
    {
        foreach (var path in paths)
            Require(policy, new(typeof(T), row, path, QueryAccessOperation.Filter, store, scope, identity));
    }

    internal static void Search(SearchIndexServices services, MultiIndexQuery<T> query,
        PageBinding<T>? binding = null, Type? resultType = null, Func<string, bool>? visible = null)
    {
        if (services.Access is not { } policy) return;
        var row = resultType ?? typeof(T);
        var store = services.Store;
        if (query.Filter is { } filter)
            CheckPaths(policy, store, row, IndexedFilter<T, T>.ReferencedPaths(filter));
        if (binding?.RuntimePaths is { } runtime) CheckPaths(policy, store, row, runtime());
        foreach (var clause in query.Clauses)
        {
            var operation = clause.Mode switch
            {
                SearchIndexMode.Exact => QueryAccessOperation.Exact,
                SearchIndexMode.FullText => QueryAccessOperation.FullText,
                SearchIndexMode.Vector => QueryAccessOperation.Vector,
                _ => throw new UnauthorizedAccessException("Unknown query operation.")
            };
            Require(policy, new(typeof(T), row, clause.Property, operation, store));
        }
        if (binding is not null)
            foreach (var field in binding.Order)
                Require(policy, new(typeof(T), row, field.Name, QueryAccessOperation.Order, store));
        Read(services, row, visible);
    }

    internal static void Join(SearchIndexServices services, string path)
    {
        if (services.Access is not { } policy) return;
        // Preserve the original Exact check for providers that predate Join.
        var operation = policy is IPropertyAccessPolicy ? QueryAccessOperation.Join : QueryAccessOperation.Exact;
        Require(policy, new(typeof(T), typeof(T), path, operation, services.Store));
    }

    internal static void ReadPath(SearchIndexServices services, string path, Type? row = null)
    {
        if (services.Access is IPropertyAccessPolicy policy &&
            !CanRead(policy, new(typeof(T), row ?? typeof(T), path, QueryAccessOperation.Read, services.Store)))
            throw Denied();
    }

    internal static IAsyncEnumerable<T> GuardRead(SearchIndexServices services, IAsyncEnumerable<T> source)
        => services.Access is IPropertyAccessPolicy ? Authorized(services, source) : source;

    private static async IAsyncEnumerable<T> Authorized(SearchIndexServices services, IAsyncEnumerable<T> source,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Read(services);
        await foreach (var item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
            yield return item;
    }

    internal static void Read(SearchIndexServices services, Type? row = null, Func<string, bool>? visible = null)
    {
        if (services.Access is IPropertyAccessPolicy policy)
            Read(policy, services.Store, row ?? typeof(T), null, null, visible);
    }

    internal static void Read(IPropertyAccessPolicy policy, object? store, Type row, string? scope,
        QueryIdentity? identity, Func<string, bool>? visible)
    {
        foreach (var path in ReadShape.Paths.GetValue(row, ReadShape.Discover))
        {
            if (visible is not null && !visible(path.Root)) continue;
            if (!policy.IsAllowed(new(typeof(T), row, path.Name, QueryAccessOperation.Read, store, scope, identity)))
                throw Denied();
        }
    }

    // Only immutable field names are cached. Never cache a grant or inspect an entity value.
    // A full read includes unindexed contract fields and any additional implementation fields
    // requested through a typed query. A complex property also controls its entire value.
    private static class ReadShape
    {
        internal readonly record struct Path(string Name, string Root);
        internal static readonly ConditionalWeakTable<Type, Path[]> Paths = new();

        internal static Path[] Discover(Type row)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
            var fields = new HashSet<string>(StringComparer.Ordinal);
            Add(typeof(T));
            if (row != typeof(T)) Add(row);
            return fields.Select(static path =>
            {
                var dot = path.IndexOf('.');
                return new Path(path, dot < 0 ? path : path[..dot]);
            }).ToArray();

            void Add(Type type)
            {
                foreach (var declaration in type.GetInterfaces().Prepend(type))
                {
                    foreach (var property in declaration.GetProperties(flags))
                    {
                        if (property.GetMethod is not { IsPublic: true } || property.GetIndexParameters().Length != 0) continue;
                        if (property.Name == "Envelope" && property.PropertyType.IsGenericType &&
                            property.PropertyType.GetGenericTypeDefinition() == typeof(IObjectEnvelope<>)) continue;
                        fields.Add(property.Name);
                    }
                    foreach (var field in declaration.GetFields(flags)) fields.Add(field.Name);
                }
                foreach (var definition in SearchIndexDiscovery.Discover(type))
                {
                    var path = definition.Path;
                    fields.Add(path);
                    for (var i = path.LastIndexOf('.'); i >= 0; i = path.LastIndexOf('.')) fields.Add(path = path[..i]);
                }
            }
        }
    }

    private static bool CanRead(IPropertyAccessPolicy policy, QueryAccessRequest request)
    {
        if (!policy.IsAllowed(request)) return false;
        var path = request.PropertyPath;
        for (int i = path.IndexOf('.'); i >= 0; i = path.IndexOf('.', i + 1))
            if (!policy.IsAllowed(request with { PropertyPath = path[..i] })) return false;
        return true;
    }

    internal static void Require(IQueryAccessPolicy policy, in QueryAccessRequest request)
    {
        if (!policy.IsAllowed(request)) throw Denied();
        if (policy is IPropertyAccessPolicy fields && request.Operation != QueryAccessOperation.Read
            && !CanRead(fields, request with { Operation = QueryAccessOperation.Read })
            && !fields.IsAllowedWhenHidden(request))
            throw Denied();
    }

    private static UnauthorizedAccessException Denied() => new("The query is outside the permitted field set.");
}
