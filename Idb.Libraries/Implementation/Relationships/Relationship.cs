using System.Linq.Expressions;
using Idb.Diagnostics;
using System.Runtime.CompilerServices;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Exceptions;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Repository;

namespace Idb.Libraries.Implementation.Relationships;

internal sealed class Relationship<TSource, TTarget, TKey> : IRelationship<TSource, TTarget, TKey>
    where TSource : class, IStoredContract<TSource>
    where TTarget : class, IStoredContract<TTarget>
{
    private readonly Func<IRepository<TSource>> _getSource;
    private readonly Func<IRepository<TTarget>> _getTarget;
    private readonly RelationshipPath _from;
    private readonly RelationshipPath _to;
    private readonly RelationshipAuthorization _authorization;
    private readonly IRelationshipPlanner _planner;
    private readonly IRelationshipAccessPolicy? _policy;
    private readonly RelationshipOptions _limits;

    public RelationshipDefinition Definition { get; }
    public RelationshipSource<TSource, TTarget, TKey> Source { get; }
    public RelationshipTarget<TTarget> Target { get; }

    internal Relationship(RelationshipDefinition definition, RelationshipPath from, RelationshipPath to,
        Func<IRepository<TSource>> getSource, Func<IRepository<TTarget>> getTarget,
        RelationshipAuthorization authorization, IRelationshipAccessPolicy? policy,
        IRelationshipPlanner planner, RelationshipOptions limits)
    {
        Definition = definition;
        _from = from;
        _to = to;
        _getSource = getSource;
        _getTarget = getTarget;
        _authorization = authorization;
        _policy = policy;
        _planner = planner;
        _limits = limits;
        Source = new(this);
        Target = new(this);
    }

    public async IAsyncEnumerable<RelationshipMatch<TSource, TTarget>> JoinAsync(
        Expression<Func<TSource, bool>>? sourceFilter = null,
        Expression<Func<TTarget, bool>>? targetFilter = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var result = await ExecuteAsync(sourceFilter, targetFilter, QueryKind.Join, cancellationToken).ConfigureAwait(false);
        foreach (var pair in result.Pairs!)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return pair;
        }
    }

    public async IAsyncEnumerable<TSource> WhereRelatedAsync(
        Expression<Func<TSource, bool>>? sourceFilter = null,
        Expression<Func<TTarget, bool>>? targetFilter = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var result = await ExecuteAsync(sourceFilter, targetFilter, QueryKind.Exists, cancellationToken).ConfigureAwait(false);
        foreach (var row in result.Sources!)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return row;
        }
    }

    public async ValueTask<RelationshipPlan> ExplainAsync(
        Expression<Func<TSource, bool>>? sourceFilter = null,
        Expression<Func<TTarget, bool>>? targetFilter = null,
        CancellationToken cancellationToken = default)
        => (await ExecuteAsync(sourceFilter, targetFilter, QueryKind.Explain, cancellationToken).ConfigureAwait(false)).Plan;

    private enum QueryKind { Join, Exists, Explain }

    private sealed record Results(RelationshipPlan Plan,
        List<RelationshipMatch<TSource, TTarget>>? Pairs = null, List<TSource>? Sources = null);

    private async ValueTask<Results> ExecuteAsync(Expression<Func<TSource, bool>>? sourceFilter,
        Expression<Func<TTarget, bool>>? targetFilter, QueryKind kind, CancellationToken cancellationToken)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(_limits.Timeout);
        var token = timer.Token;
        DatabaseTelemetryScope observation = default;
        try
        {
            var grant = await _authorization.AuthorizeAsync(Definition, _policy, token).ConfigureAwait(false);
            var left = RelationshipPredicate.Freeze(sourceFilter);
            var right = RelationshipPredicate.Freeze(targetFilter);
            var source = _getSource();
            var target = _getTarget();
            var first = Bind(source, Definition.Source);
            var second = Bind(target, Definition.Target);
            observation = DatabaseTelemetryScope.Start(first.StoragePolicy.Telemetry ?? second.StoragePolicy.Telemetry,
                DatabaseComponent.Repository, DatabaseOperation.Query, log: true);
            RelationshipFiles.ValidateRoots(first.File?.ReadLease, second.File?.ReadLease);
            await source.InitializeAsync(token).ConfigureAwait(false);
            await target.InitializeAsync(token).ConfigureAwait(false);

            for (var attempt = 1; attempt <= _limits.MaximumAttempts; attempt++)
            {
                if (attempt != 1)
                {
                    await Task.Delay(1 << Math.Min(attempt - 1, 6), token).ConfigureAwait(false);
                    await _authorization.RevalidateAsync(Definition, _policy, grant, token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                // Capture both stamps before either input, including for empty results.
                var a = first.Capture();
                var b = second.Capture();
                if (!a.HasValue || !b.HasValue) continue;
                using var src = new RelationshipInput<TSource>(first, source.RunningVersion, _from, left, grant.Source, _limits, a.Value);
                using var dst = new RelationshipInput<TTarget>(second, target.RunningVersion, _to, right, grant.Target, _limits, b.Value);
                await RelationshipFiles.CaptureAsync(src, dst, token).ConfigureAwait(false);
                if (!await src.PrepareAsync(token).ConfigureAwait(false)
                    || !await dst.PrepareAsync(token).ConfigureAwait(false)) continue;

                var plan = Plan(src, dst, attempt, token);
                if (!src.Valid || !dst.Valid) continue;
                var result = kind == QueryKind.Explain || plan.SourceKeysToRead == 0 || plan.TargetKeysToRead == 0
                    ? new Results(plan, [], [])
                    : await MatchAsync(plan, kind, src, dst, token).ConfigureAwait(false);
                await _authorization.RevalidateAsync(Definition, _policy, grant, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!src.Valid || !dst.Valid) continue;
                observation.Complete();
                return result;
            }
            throw new RelationshipConcurrencyException();
        }
        catch (OperationCanceledException error) when (timer.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            var timeout = new TimeoutException("The linked read exceeded its configured time limit.", error);
            observation.Fail(timeout);
            throw timeout;
        }
        catch (Exception error)
        {
            observation.Fail(error);
            throw;
        }
    }

    private static RelationshipEndpoint<T> Bind<T>(IRepository<T> repository, string key) where T : class, IStoredContract<T>
        => repository is IRelationshipParticipant<T> participant ? participant.Bind(key)
            : throw new NotSupportedException("Both relationship endpoints must support consistent local reads.");

    private RelationshipPlan Plan(RelationshipInput<TSource> source, RelationshipInput<TTarget> target,
        int attempt, CancellationToken token)
    {
        var strategy = _planner.Choose(source.Estimate, target.Estimate);
        if (strategy != RelationshipStrategy.FilteredHash)
        {
            if (!RelationshipPlanner.CanProbe(source.Estimate) || !RelationshipPlanner.CanProbe(target.Estimate))
                throw new NotSupportedException("The selected join plan requires two usable key indexes.");
            if (strategy == RelationshipStrategy.SourceFirst) Narrow(source, target, token);
            else if (strategy == RelationshipStrategy.TargetFirst) Narrow(target, source, token);
            else throw new NotSupportedException("Unknown relationship strategy.");
        }
        return new(strategy, source.Estimate, target.Estimate, source.ReadCount, target.ReadCount, attempt);
    }

    private static void Narrow<TFirst, TSecond>(RelationshipInput<TFirst> first, RelationshipInput<TSecond> second,
        CancellationToken token) where TFirst : class, IStoredContract<TFirst> where TSecond : class, IStoredContract<TSecond>
    {
        var values = first.Select(null, token);
        var surviving = second.Select(values, token);
        if (surviving.Count < values.Count) first.Select(surviving, token);
    }

    private async ValueTask<Results> MatchAsync(RelationshipPlan plan, QueryKind kind,
        RelationshipInput<TSource> source, RelationshipInput<TTarget> target, CancellationToken token)
    {
        if (kind == QueryKind.Exists)
        {
            var ids = new HashSet<object>();
            var rows = new List<TSource>();
            await target.ReadAsync((_, id) => ids.Add(id), token).ConfigureAwait(false);
            if (ids.Count != 0 && target.Valid && source.Valid)
                await source.ReadAsync((row, id) =>
                {
                    if (!ids.Contains(id)) return;
                    CheckLimit(rows.Count);
                    rows.Add(row);
                }, token).ConfigureAwait(false);
            return new(plan, Sources: rows);
        }

        // One-to-many joins usually have one target for a key. Allocate overflow
        // lists only for repeated values, preserving every matching physical record.
        var first = new Dictionary<object, TTarget>();
        Dictionary<object, List<TTarget>>? extra = null;
        var pairs = new List<RelationshipMatch<TSource, TTarget>>();
        await target.ReadAsync((row, id) =>
        {
            if (first.TryAdd(id, row)) return;
            extra ??= new();
            if (!extra.TryGetValue(id, out var more)) extra[id] = more = [];
            more.Add(row);
        }, token).ConfigureAwait(false);

        if (first.Count != 0 && target.Valid && source.Valid)
            await source.ReadAsync((row, id) =>
            {
                if (!first.TryGetValue(id, out var match)) return;
                CheckLimit(pairs.Count);
                pairs.Add(new(row, match));
                if (extra is null || !extra.TryGetValue(id, out var more)) return;
                foreach (var duplicate in more)
                {
                    token.ThrowIfCancellationRequested();
                    CheckLimit(pairs.Count);
                    pairs.Add(new(row, duplicate));
                }
            }, token).ConfigureAwait(false);
        return new(plan, pairs);

        void CheckLimit(int count)
        {
            if (count >= _limits.MaximumResults) throw new RelationshipLimitException(nameof(_limits.MaximumResults));
        }
    }
}
