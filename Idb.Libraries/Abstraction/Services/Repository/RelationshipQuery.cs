// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Relationships;

/// <summary>The target of one declared relationship. Filters are applied before matching.</summary>
public sealed class RelationshipTarget<T>
{
    internal object Owner { get; }
    internal Expression<Func<T, bool>>? Filter { get; }

    internal RelationshipTarget(object owner, Expression<Func<T, bool>>? filter = null)
        => (Owner, Filter) = (owner, filter);

    public RelationshipTarget<T> Where(Expression<Func<T, bool>> predicate)
        => new(Owner, RelationshipPredicate.And(Filter, predicate));
}

/// <summary>Query expression support for a declared equality join. Each enumeration performs a new read.</summary>
public sealed class RelationshipSource<TSource, TTarget, TKey>
    where TSource : class, IStoredContract<TSource>
    where TTarget : class, IStoredContract<TTarget>
{
    private readonly IRelationship<TSource, TTarget, TKey> _relationship;
    private readonly Expression<Func<TSource, bool>>? _filter;

    internal RelationshipSource(IRelationship<TSource, TTarget, TKey> relationship, Expression<Func<TSource, bool>>? filter = null)
        => (_relationship, _filter) = (relationship, filter);

    public RelationshipSource<TSource, TTarget, TKey> Where(Expression<Func<TSource, bool>> predicate)
        => new(_relationship, RelationshipPredicate.And(_filter, predicate));

    public IAsyncEnumerable<TResult> Join<TResult>(
        RelationshipTarget<TTarget> inner,
        Expression<Func<TSource, TKey>> outerKeySelector,
        Expression<Func<TTarget, TKey>> innerKeySelector,
        Func<TSource, TTarget, TResult> resultSelector)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(resultSelector);
        if (!ReferenceEquals(_relationship, inner.Owner)
            || RelationshipPath.NameOf(outerKeySelector) != _relationship.Definition.SourcePath
            || RelationshipPath.NameOf(innerKeySelector) != _relationship.Definition.TargetPath)
            throw new NotSupportedException("The query must use the two endpoints and keys of the same declared relationship.");

        return Project();

        async IAsyncEnumerable<TResult> Project([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var pair in _relationship.JoinAsync(_filter, inner.Filter, cancellationToken).ConfigureAwait(false))
                yield return resultSelector(pair.Source, pair.Target);
        }
    }
}
