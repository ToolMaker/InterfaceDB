// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class RepositoryNotificationTests
{
    private sealed class Handler<TEvent>(Func<TEvent, CancellationToken, ValueTask> handle)
        : INotificationHandler<TEvent>
    {
        public ValueTask HandleAsync(TEvent notification, CancellationToken cancellationToken)
            => handle(notification, cancellationToken);
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task TypedHandlersObserveTheSameFilteredSnapshotsAsCallbacks(bool segment)
    {
        await using var fixture = new Fixture(segment);
        using var lifetime = new CancellationTokenSource();
        var creates = new ConcurrentQueue<RepositoryCreated<IRecord>>();
        var changes = new ConcurrentQueue<RepositoryChange<IRecord>>();
        var deletes = new ConcurrentQueue<RepositoryDeleted<IRecord>>();
        Handler<T> Capture<T>(ConcurrentQueue<T> queue) => new((item, token) =>
        {
            if (token != lifetime.Token) throw new InvalidOperationException("Wrong subscriber lifetime.");
            queue.Enqueue(item);
            return ValueTask.CompletedTask;
        });
        var source = fixture.Notifications;
        using var a = source.SubscribeCreated(Capture(creates), r => r.Language == "en", lifetime.Token);
        using var b = source.SubscribeChanged(Capture(changes), r => r.Language == "en", lifetime.Token);
        using var c = source.SubscribeDeleted(Capture(deletes), r => r.Language == "en", lifetime.Token);
        await Task.WhenAll(a.Ready, b.Ready, c.Ready);

        var accepted = await fixture.Repository.SaveAsync(new Record { Id = "accepted", Value = 3 });
        var other = await fixture.Repository.SaveAsync(new Record { Id = "other", Language = "fr" });
        other.Value = 1;
        await fixture.Repository.SaveAsync(other);
        await fixture.Repository.DeleteAsync(other);
        accepted.Value = 4;
        accepted = await fixture.Repository.SaveAsync(accepted);
        accepted = await fixture.Repository.SaveAsync(accepted);
        accepted.Value = 500;
        await fixture.Repository.DeleteAsync(accepted);
        await Idle(a, b, c);

        Assert.AreEqual(3, creates.Single().Entity.Value);
        Assert.IsNotNull(creates.Single().Entity.Envelope);
        Assert.AreEqual(4, changes.Single().Entity.Value);
        Assert.AreEqual(nameof(IRecord.Value), changes.Single().ChangedProperties.Single());
        Assert.AreEqual(4, deletes.Single().Entity.Value);
        Assert.IsNull(deletes.Single().Entity.Envelope);
        foreach (var subscriber in new[] { a, b, c })
        {
            Assert.AreEqual(1L, subscriber.DeliveredCount);
            Assert.AreEqual(1L, subscriber.FilteredCount);
        }
    }

    private sealed class ViewHandler : INotificationHandler<RepositoryCreated<IRecord>>
    {
        internal readonly ConcurrentQueue<string> Seen = new();

        public ValueTask HandleAsync(RepositoryCreated<IRecord> notification, CancellationToken cancellationToken)
        {
            Seen.Enqueue(notification.Entity.Id);
            notification.Entity.Id = "private edit";
            return ValueTask.CompletedTask;
        }
    }

    private sealed class View([FromKeyedServices("selected")] IRepositoryNotifications<IRecord> source,
        INotificationHandler<RepositoryCreated<IRecord>> handler) : IDisposable
    {
        internal IRepositorySubscription Subscription { get; } = source.SubscribeCreated(handler);
        public void Dispose() => Subscription.Dispose();
    }

    [TestMethod]
    public async Task InjectedViewsHaveIndependentSubscriptionsAndObserveOnlyTheirSelectedRepository()
    {
        var policy = StoragePolicy.Default with { RepositoryNotifications = new() };
        var services = new ServiceCollection();
        services.AddMemoryRepository<IRecord>("other", storagePolicy: policy);
        services.AddMemoryRepository<IRecord>("selected", storagePolicy: policy);
        services.AddScoped<INotificationHandler<RepositoryCreated<IRecord>>, ViewHandler>();
        services.AddScoped<View>();
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var repository = provider.GetInterfaceDbRepository<IRecord>("selected");
        var other = provider.GetInterfaceDbRepository<IRecord>("other");
        await using var screen = provider.CreateAsyncScope();
        var open = screen.ServiceProvider.GetRequiredService<View>();
        var first = (ViewHandler)screen.ServiceProvider.GetRequiredService<INotificationHandler<RepositoryCreated<IRecord>>>();
        await repository.SaveAsync(new Record { Id = "before second subscription" });
        await Idle(open.Subscription);

        ViewHandler second;
        IRepositorySubscription closed;
        await using (var another = provider.CreateAsyncScope())
        {
            second = (ViewHandler)another.ServiceProvider.GetRequiredService<INotificationHandler<RepositoryCreated<IRecord>>>();
            closed = another.ServiceProvider.GetRequiredService<View>().Subscription;
            await Task.WhenAll(closed.Ready, open.Subscription.Ready);
            await other.SaveAsync(new Record { Id = "different repository" });
            await repository.SaveAsync(new Record { Id = "both" });
            await Idle(open.Subscription, closed);
        }

        Assert.IsTrue(closed.IsDisposed);
        Assert.AreEqual(RepositorySubscriptionEndReason.Disposed, await closed.Completion);
        await repository.SaveAsync(new Record { Id = "first only" });
        await Idle(open.Subscription);
        CollectionAssert.AreEqual(new[] { "before second subscription", "both", "first only" }, first.Seen.ToArray());
        CollectionAssert.AreEqual(new[] { "both" }, second.Seen.ToArray());
        Assert.IsNotNull(await repository.SearchFirstAsync(r => r.Id == "both"));
        Assert.IsNull(await repository.SearchFirstAsync(r => r.Id == "private edit"));
    }

    [TestMethod]
    public async Task FailingOrExpiredHandlersDoNotAffectSavesOrOtherSubscribers()
    {
        await using var fixture = new Fixture(false);
        var source = fixture.Notifications;
        var handler = new Handler<RepositoryCreated<IRecord>>((_, _) => throw new InvalidOperationException());
        using var failed = source.SubscribeCreated(handler);
        using var expired = source.SubscribeCreated(handler, keepAlive: () => ValueTask.FromResult(false));
        using var callback = source.SubscribeCreated(_ => ValueTask.CompletedTask);
        await fixture.Repository.SaveAsync(new Record { Id = "visible" });
        await Idle(failed, expired, callback);
        Assert.IsTrue(failed.IsDisposed);
        Assert.IsTrue(expired.IsDisposed);
        Assert.AreEqual(RepositorySubscriptionEndReason.CallbackFailed, await failed.Completion);
        Assert.AreEqual(RepositorySubscriptionEndReason.KeepAliveExpired, await expired.Completion);
        Assert.AreEqual(1L, callback.DeliveredCount);
        Assert.IsNotNull(await fixture.Repository.SearchFirstAsync(r => r.Id == "visible"));
    }

    [TestMethod]
    public async Task ClosingTheViewCancelsAnInFlightHandlerAndDiscardsQueuedWork()
    {
        await using var fixture = new Fixture(true);
        using var lifetime = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var handler = new Handler<RepositoryCreated<IRecord>>(async (_, token) =>
        {
            Interlocked.Increment(ref count);
            entered.TrySetResult();
            try { await Task.Delay(TimeSpan.FromSeconds(15), token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { stopped.TrySetResult(); }
        });
        using var subscriber = fixture.Notifications.SubscribeCreated(handler, lifetime: lifetime.Token);
        try
        {
            await fixture.Repository.SaveAsync(new Record { Id = "first" });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await fixture.Repository.SaveAsync(new Record { Id = "queued" });
        }
        finally { lifetime.Cancel(); }
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await Idle(subscriber);
        Assert.AreEqual(RepositorySubscriptionEndReason.Cancelled, await subscriber.Completion);
        Assert.AreEqual(1, count);
    }

    [TestMethod]
    [DataRow(true)] [DataRow(false)]
    public async Task OnlyTheSubscriptionLifetimeCanCancelAnInFlightHandler(bool useLifetime)
    {
        await using var fixture = new Fixture(false);
        using var lifetime = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler<RepositoryCreated<IRecord>>(async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task;
            if (!useLifetime) throw new OperationCanceledException(new CancellationToken(canceled: true));
            token.ThrowIfCancellationRequested();
        });
        using var subscription = fixture.Notifications.SubscribeCreated(handler, lifetime: lifetime.Token);
        await fixture.Repository.SaveAsync(new Record { Id = "cancel in flight" });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));

        // Run the handler after its token signals but before the subscription sees the signal.
        // An unrelated timeout at the same point must still count as a callback failure.
        using var resume = new ManualResetEventSlim();
        using var pause = lifetime.Token.Register(() =>
        {
            release.TrySetResult();
            resume.Wait(TimeSpan.FromSeconds(15));
        });
        var cancellation = lifetime.CancelAsync();
        try { await Idle(subscription); }
        finally { resume.Set(); await cancellation; }
        Assert.AreEqual(useLifetime ? RepositorySubscriptionEndReason.Cancelled : RepositorySubscriptionEndReason.CallbackFailed,
            await subscription.Completion);
        Assert.AreEqual(0L, subscription.DeliveredCount);
    }

    [TestMethod]
    public async Task CancellingDuringKeepAliveSkipsThePendingCallback()
    {
        await using var fixture = new Fixture(false);
        using var lifetime = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new ViewHandler();
        using var subscription = fixture.Notifications.SubscribeCreated(view, lifetime: lifetime.Token,
            keepAlive: () => { entered.TrySetResult(); return new(release.Task); });
        await fixture.Repository.SaveAsync(new Record { Id = "closing" });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        using var resume = new ManualResetEventSlim();
        using var pause = lifetime.Token.Register(() =>
        {
            release.TrySetResult(true);
            resume.Wait(TimeSpan.FromSeconds(15));
        });
        var cancellation = lifetime.CancelAsync();
        try { await Idle(subscription); }
        finally { resume.Set(); await cancellation; }
        Assert.AreEqual(RepositorySubscriptionEndReason.Cancelled, await subscription.Completion);
        Assert.IsEmpty(view.Seen);
        Assert.AreEqual(0L, subscription.DeliveredCount);
    }

    [TestMethod]
    public async Task SlowHandlerExhaustsOnlyItsOwnQueue()
    {
        await using var fixture = new Fixture(true, options: new() { QueueCapacity = 1 });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new Handler<RepositoryCreated<IRecord>>(async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        using var blocked = fixture.Notifications.SubscribeCreated(slow);
        using var responsive = fixture.Notifications.SubscribeCreated(new ViewHandler());
        try
        {
            await fixture.Repository.SaveAsync(new Record { Id = "one" });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await Idle(responsive);
            await fixture.Repository.SaveAsync(new Record { Id = "two" });
            await Idle(responsive);
            await fixture.Repository.SaveAsync(new Record { Id = "three" });
            await Idle(responsive);
            Assert.AreEqual(RepositorySubscriptionEndReason.QueueOverflow,
                await blocked.Completion.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.AreEqual(3L, responsive.DeliveredCount);
            Assert.IsFalse(responsive.IsDisposed);
            Assert.AreEqual(3, await fixture.Repository.QueryManyAsync(_ => true).CountAsync());
        }
        finally { release.TrySetResult(); await Idle(blocked); }
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task HandlerWritesPreserveTheSubscriptionLoopPolicy(bool receiveOwnWrites)
    {
        await using var fixture = new Fixture(false);
        var saved = await fixture.Repository.SaveAsync(new Record { Id = "score" });
        var handler = new Handler<RepositoryChange<IRecord>>(async (change, token) =>
        {
            if (change.Entity.Value == 1)
            {
                change.Entity.Value++;
                await fixture.Repository.SaveAsync(change.Entity, token);
            }
        });
        using var subscription = fixture.Notifications.SubscribeChanged(handler, _ => true, receiveOwnWrites: receiveOwnWrites);
        saved.Value = 1;
        await fixture.Repository.SaveAsync(saved);
        await Idle(subscription);
        Assert.AreEqual(receiveOwnWrites ? 2L : 1L, subscription.DeliveredCount);
        Assert.IsFalse(subscription.IsDisposed);
        Assert.AreEqual(2, (await fixture.Repository.QuerySingleAsync(_ => true)).Value);
    }

    [TestMethod]
    public async Task TypedHandlersRequireOptInAndRejectMissingHandlersAndFilters()
    {
        await using var fixture = new Fixture(false, enabled: false);
        var source = fixture.Notifications;
        var changed = new Handler<RepositoryChange<IRecord>>((_, _) => ValueTask.CompletedTask);
        Assert.ThrowsExactly<InvalidOperationException>(() => source.SubscribeCreated(new ViewHandler()));
        Assert.ThrowsExactly<ArgumentNullException>(() => source.SubscribeChanged(changed, null!));
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            source.SubscribeDeleted((INotificationHandler<RepositoryDeleted<IRecord>>)null!));
    }
}
