// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Notifications;

/// <summary>An isolated copy of the newly committed entity with its envelope.</summary>
public readonly record struct RepositoryCreated<TContract>(TContract Entity);

/// <summary>The last committed values of a deleted entity, detached from its envelope.</summary>
public readonly record struct RepositoryDeleted<TContract>(TContract Entity);

/// <summary>
/// Attach an injected handler to one existing repository subscription. Each handler has
/// its own filter, queue and lifetime. The caller owns the handler and the returned subscription.
/// The handler receives the caller's lifetime token. Disposing a subscription detaches it
/// without cancelling an already running callback.
/// </summary>
public static class RepositoryNotificationExtensions
{
    /// <summary>Observe new entities admitted after registration.</summary>
    public static IRepositorySubscription SubscribeCreated<TContract>(
        this IRepositoryNotifications<TContract> source, INotificationHandler<RepositoryCreated<TContract>> handler,
        Expression<Func<TContract, bool>>? filter = null, CancellationToken lifetime = default,
        Func<ValueTask<bool>>? keepAlive = null, bool receiveOwnWrites = false)
        where TContract : class, IStoredContract<TContract>
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(handler);
        return source.SubscribeCreated(entity => handler.HandleAsync(new(entity), lifetime),
            filter, lifetime, keepAlive, receiveOwnWrites);
    }

    /// <summary>Observe changes matching the committed after-state filter.</summary>
    public static IRepositorySubscription SubscribeChanged<TContract>(
        this IRepositoryNotifications<TContract> source, INotificationHandler<RepositoryChange<TContract>> handler,
        Expression<Func<TContract, bool>> filter, CancellationToken lifetime = default,
        Func<ValueTask<bool>>? keepAlive = null, bool receiveOwnWrites = false)
        where TContract : class, IStoredContract<TContract>
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(filter);
        return source.SubscribeChanged(change => handler.HandleAsync(change, lifetime),
            filter, lifetime, keepAlive, receiveOwnWrites);
    }

    /// <summary>Observe deletions matching the last committed values.</summary>
    public static IRepositorySubscription SubscribeDeleted<TContract>(
        this IRepositoryNotifications<TContract> source, INotificationHandler<RepositoryDeleted<TContract>> handler,
        Expression<Func<TContract, bool>>? filter = null, CancellationToken lifetime = default,
        Func<ValueTask<bool>>? keepAlive = null, bool receiveOwnWrites = false)
        where TContract : class, IStoredContract<TContract>
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(handler);
        return source.SubscribeDeleted(entity => handler.HandleAsync(new(entity), lifetime),
            filter, lifetime, keepAlive, receiveOwnWrites);
    }
}
