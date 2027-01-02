// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories;

/// <summary>Typed continuation queries on ordinary repositories. Page size is independent of each nearest limit.</summary>
public static class QueryPageExtensions
{
    /// <summary>Browse an indexed predicate or evaluate one Boolean match over an optional eligible population.</summary>
    public static ValueTask<IPage<T>> QueryPageAsync<T>(this IRepository<T> repository,
        Expression<Func<T, bool>>? match = null, int pageSize = 100, string? continuation = null,
        Expression<Func<T, bool>>? filter = null, QueryOrder<T>? order = null,
        PageConsistency consistency = PageConsistency.Automatic, int maximumCandidates = 10_000,
        bool allowApproximate = false, int offset = 0, CancellationToken cancellationToken = default,
        Action<PaginationOptions<T>>? pagination = null, int? pageNumber = null)
        where T : class, IStoredContract<T> =>
        PageSession<T>.ReadAsync(repository, filter, match, null, order, pageSize, continuation, consistency,
            maximumCandidates, allowApproximate, offset, cancellationToken,
            settings: PaginationOptions<T>.Bind(pagination), pageNumber: pageNumber);

    /// <summary>Independent indexed branches. All views share one combined boundary and token.</summary>
    public static async ValueTask<IMultiIndexPage<T>> QueryPageAsync<T>(this IRepository<T> repository,
        Expression<Func<T, bool>>[] branches, int pageSize = 100, string? continuation = null,
        Expression<Func<T, bool>>? filter = null, QueryOrder<T>? order = null,
        PageConsistency consistency = PageConsistency.Automatic, int maximumCandidates = 10_000,
        bool allowApproximate = false, int offset = 0, CancellationToken cancellationToken = default,
        Action<PaginationOptions<T>>? pagination = null, int? pageNumber = null)
        where T : class, IStoredContract<T>
    {
        ArgumentNullException.ThrowIfNull(branches);
        return (IMultiIndexPage<T>)await PageSession<T>.ReadAsync(repository, filter, null, branches, order,
            pageSize, continuation, consistency, maximumCandidates, allowApproximate, offset, cancellationToken,
            settings: PaginationOptions<T>.Bind(pagination), pageNumber: pageNumber)
            .ConfigureAwait(false);
    }
}
