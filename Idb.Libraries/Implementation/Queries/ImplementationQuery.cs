// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Reflection;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories.Envelopes;

namespace InterfaceDB.Repositories;

// Resolve the actual interface getter. A shadow member with the same spelling
// must never acquire another property's index or projection privilege.
internal sealed class ImplementationQuery<T, TItem> : ExpressionVisitor
    where T : class, IStoredContract<T> where TItem : class, T
{
    private readonly ParameterExpression _item;
    private readonly ParameterExpression _contract = Expression.Parameter(typeof(T), "row");

    private ImplementationQuery(ParameterExpression item) => _item = item;

    internal static Expression<Func<T, bool>> Map(Expression<Func<TItem, bool>> expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (expression is Expression<Func<T, bool>> contract) return contract;
        var visitor = new ImplementationQuery<T, TItem>(expression.Parameters[0]);
        return Expression.Lambda<Func<T, bool>>(visitor.Visit(expression.Body)!, visitor._contract);
    }

    protected override Expression VisitParameter(ParameterExpression node) =>
        node == _item ? _contract : base.VisitParameter(node);

    protected override Expression VisitMember(MemberExpression node)
        => node.Expression == _item && node.Member is PropertyInfo property
            ? Expression.Property(_contract, ContractProperty(property)) : base.VisitMember(node);

    private static PropertyInfo ContractProperty(PropertyInfo property)
    {
        if (property.DeclaringType!.IsAssignableFrom(typeof(T))) return property;
        if (!typeof(TItem).IsInterface && !property.IsDefined(typeof(NotSearchIndexedAttribute)) &&
            !property.IsDefined(typeof(EncryptedStorageFieldAttribute)))
            foreach (var definition in SearchIndexDiscovery.Discover(typeof(T)))
            {
                if (definition.Accessors[0] is not PropertyInfo source || source.DeclaringType?.IsInterface != true) continue;
                var map = typeof(TItem).GetInterfaceMap(source.DeclaringType);
                int index = Array.IndexOf(map.InterfaceMethods, source.GetMethod);
                if (index >= 0 && map.TargetMethods[index] == property.GetMethod) return source;
            }
        throw new NotSupportedException("Implementation paging requires an indexed property mapped to the stored contract.");
    }

    internal static TItem Item(T entity) => ContractInstance<T>.TryRead<TItem>(entity, out var value)
        ? value : throw new QueryContinuationException(ContinuationFailure.Stale);

    internal static async ValueTask<IPage<TItem>> ReadAsync(IRepository<T> repository,
        Expression<Func<TItem, bool>>? filter, Expression<Func<TItem, bool>>? match,
        Expression<Func<TItem, bool>>[]? branches, QueryOrder<TItem>? order, int size, string? token,
        PageConsistency consistency, int candidates, bool approximate, int offset, CancellationToken cancellation,
        Action<PaginationOptions<TItem>>? pagination, int? pageNumber)
    {
        var mappedOrder = order is null ? null : new QueryOrder<T>(order.Fields.Select(field =>
        {
            var property = ContractProperty(field.Property);
            return field with { Name = property.Name, Property = property };
        }).ToArray());
        // A sealed type can also have its own scalar indexes. Keep that
        // predicate on the runtime store and intersect by physical identity.
        if (filter is null && match is not null && !PageBinding<T>.HasMarker(match.Body))
        {
            filter = match;
            match = null;
        }
        Expression<Func<T, bool>>? mapped = null;
        Func<QueryArguments, (LambdaExpression Filter, Func<string[]> Paths)>? runtime = null;
        if (filter is not null)
        {
            try { mapped = Map(filter); }
            catch (NotSupportedException) when (typeof(TItem).IsSealed)
            {
                IndexedFilter<T, TItem>.Validate(filter);
                try { IndexedFilter<TItem, TItem>.Validate(filter); }
                catch (ArgumentException)
                {
                    throw new NotSupportedException("An implementation-only filter must use scalar indexes declared together on the sealed type.");
                }
                runtime = arguments => (arguments.Bind(filter), () => IndexedFilter<T, TItem>.ReferencedPaths(filter));
            }
        }
        var page = await PageSession<T>.ReadAsync(repository, mapped,
            match is null ? null : Map(match), branches?.Select(Map).ToArray(), mappedOrder, size, token, consistency,
            candidates, approximate, offset, cancellation, typeof(TItem), runtime,
            PaginationOptions<TItem>.Bind(pagination, ContractProperty), pageNumber).ConfigureAwait(false);
        if (page is IPage<TItem> compatible) return compatible;
        // Only the entity type changes. Keep the immutable evidence and its order.
        var items = new TItem[page.Items.Count];
        for (int i = 0; i < items.Length; i++) items[i] = Item(page.Items[i]);
        var content = new PageContent<TItem>(Array.AsReadOnly(items), page.Evidence);
        return branches is null ? new QueryPageResult<TItem>(content, page.NextToken, page.Diagnostics, page.PreviousToken)
            : new MultiIndexPage<TItem>(content, page.NextToken, page.Diagnostics, branches.Length, page.PreviousToken);
    }
}
