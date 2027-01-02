// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories.Synchronization;

namespace InterfaceDB.Repositories;

internal interface IPageRouter<T> where T : class, IStoredContract<T>
{
    ValueTask<IPage<T>> ReadPageAsync(Func<IRepository<T>, ValueTask<IPage<T>>> operation, CancellationToken token);
}

internal static partial class PageSession<T> where T : class, IStoredContract<T>
{
    // An unrelated repository over the same contract must never inherit a previous view.
    private static readonly string LocalPrincipal = QueryFingerprint.Hash("local");
    private sealed class Owner
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly string Store;
        internal Owner() => Store = QueryFingerprint.Hash(Id);
    }
    private static readonly ConditionalWeakTable<IRepository<T>, Owner> Owners = new();

    internal static ValueTask<IPage<T>> ReadAsync(IRepository<T> repository, Expression<Func<T, bool>>? filter,
        Expression<Func<T, bool>>? match, Expression<Func<T, bool>>[]? branches, QueryOrder<T>? order, int pageSize,
        string? continuation, PageConsistency consistency, int maximumCandidates, bool allowApproximate, int offset,
        CancellationToken token, Type? resultType = null, Func<QueryArguments, (LambdaExpression Filter, Func<string[]> Paths)>? runtime = null,
        PaginationRules? settings = null, int? pageNumber = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        token.ThrowIfCancellationRequested();
        if (pageSize is < 1 or > 10_000) throw new ArgumentOutOfRangeException(nameof(pageSize));
        if (maximumCandidates is < 1 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(maximumCandidates));
        if (!Enum.IsDefined(consistency)) throw new ArgumentOutOfRangeException(nameof(consistency));
        if (offset != 0) throw new ArgumentException("Use a continuation for paging. Offset is reserved for MultiIndexQuery.", nameof(offset));
        if (pageNumber is < 1 || (pageNumber - 1L) * pageSize > int.MaxValue - pageSize)
            throw new ArgumentOutOfRangeException(nameof(pageNumber));
        var binding = new PageBinding<T>(filter, match, branches, order, runtime: runtime);
        var bookmark = continuation is null ? ((Guid, int)?)null : PageToken.Decode(continuation);
        ValueTask<IPage<T>> Read(IRepository<T> source) => ExecuteAsync(source, binding, pageSize, bookmark, consistency,
            maximumCandidates, allowApproximate, resultType ?? typeof(T), token, settings, pageNumber);
        return repository is IPageRouter<T> router ? router.ReadPageAsync(Read, token) : Read(repository);
    }

    private static async ValueTask<IPage<T>> ExecuteAsync(IRepository<T> repository, PageBinding<T> binding, int pageSize,
        (Guid Id, int Position)? bookmark, PageConsistency consistency, int maximumCandidates, bool allowApproximate,
        Type resultType, CancellationToken token, PaginationRules? settings, int? pageNumber, bool allowRecovery = true)
    {
        var context = repository as ISearchContext<T>;
        var services = context?.SearchServices ?? SearchIndexServices.Default;
        var pages = services.Pages;
        var seek = repository is IPageViewSource { HasOrderedView: true };
        if (binding.RuntimeFilter is not null && !seek)
            throw new NotSupportedException("This provider does not expose isolated implementation indexes.");
        var location = binding.RuntimeFilter is not null ? "Embedded implementation indexes"
            : context?.PageLocation ?? "Authorized snapshot";
        // Validate before consulting a plan, index statistics or a retained page, including on resume.
        context?.ValidateSearch(binding.Query, binding, resultType);
        var plan = binding.Plan(services, resultType, seek, location, consistency, false, out var cached);
        var query = binding.Query;
        int largest = query.Clauses.Length == 0 ? 0 : query.Clauses.Max(c => c.Nearest);
        if (largest > maximumCandidates) throw new ArgumentOutOfRangeException(nameof(maximumCandidates));
        if (maximumCandidates > plan.Policy.MaximumCandidates)
            throw new QueryBudgetExceededException("The candidate request exceeds the configured planning policy.");
        PageWindow? window = null;
        if (bookmark is { } cursor)
        {
            window = pages.Windows.Find(cursor.Id) ?? throw new QueryContinuationException(ContinuationFailure.ExpiredOrEvicted);
            if (window.Id != cursor.Id) throw new QueryContinuationException(ContinuationFailure.Incompatible);
        }
        int limit = Math.Min(pageSize, maximumCandidates);
        var inputs = PageInputs.Resolve(binding, plan, services, settings, limit, maximumCandidates, bookmark.HasValue, seek);
        var policy = pages.Rule(typeof(T), settings, StrategyTarget.Combined);
        var estimate = window is null && plan.Shape.CanSeek && consistency == PageConsistency.Automatic &&
            !policy.Required && inputs.Preferred is null;
        var selective = estimate && pageNumber is null && query.Filter is { } predicate &&
            context?.HasSelectiveAccess(predicate, Math.Min(maximumCandidates, 512)) == true;
        WordTerm[]? terms = null;
        bool dense = false;
        if (estimate && resultType == typeof(T) && !binding.Grouped && query.Filter is null &&
            plan.Order.Length > 0 && query.Clauses is [{ Mode: SearchIndexMode.FullText } word])
        {
            terms = WordAnalyzer.Parse((string)word.Value, token);
            dense = terms is [{ Prefix: false } term] &&
                context?.HasDenseWord(word.Property, term.Word, plan.Order, limit, maximumCandidates) == true;
        }
        var request = new PageRequest(plan.Shape, limit, maximumCandidates, largest, bookmark.HasValue,
            window?.Strategy ?? plan.Policy.PreferredStrategy ?? inputs.Preferred, selective)
        {
            PageNumber = pageNumber,
            CanPosition = inputs.CanPosition, HasDenseMatches = dense,
            CanCheckpoint = plan.Shape.CanSeek,
            IndexStrategies = inputs.Describe()
        };
        if (window?.Traversal == PageTraversal.OrderedSeek && pageNumber is not null)
            throw new NotSupportedException("A seek bookmark has no rank. Start a numbered query to jump by position.");
        var (choice, version, fallback) = pages.Choose(request, policy);
        var traversal = choice.Delivery.Traversal;
        if (window is not null && (window.Strategy != choice.Name || window.Traversal != traversal))
            throw new QueryContinuationException(ContinuationFailure.Incompatible);
        if (pageNumber is not null && choice.Delivery.MaximumItems != pageSize)
            throw new NotSupportedException("Numbered navigation requires a strategy that accepts the full page size.");
        bool ordered = traversal == PageTraversal.OrderedSeek;
        var partitioner = choice.Delivery.Partitioner;
        int start = pageNumber is { } number ? checked((number - 1) * (partitioner is null ? pageSize : 1))
            : ordered ? 0 : bookmark?.Position ?? 0;
        bool backwards = ordered && bookmark?.Position == 1;
        var execution = new PageExecution(plan, choice.Delivery, backwards ? window?.First : window?.Boundary)
        {
            Inputs = inputs, SingleWordTerms = terms, RuntimeFilter = binding.RuntimeFilter, Start = start, Backwards = backwards,
            Checkpoints = window?.Checkpoints, CombinedFallback = fallback,
            CanReplanAfterRepair = allowRecovery && bookmark is null
        };
        using var measurement = PageMeasurement.Begin(execution);
        query = query with { Execution = execution, AllowApproximate = allowApproximate,
            MaximumCandidates = maximumCandidates, Limit = choice.Delivery.MaximumItems };
        query.Validate();
        var owner = Owners.GetValue(repository, static _ => new Owner());
        var endpoint = repository is IRepositoryCacheIdentity identity
            ? await identity.GetCacheIdentityAsync(token).ConfigureAwait(false) : null;
        var scope = pages.Scope is null ? null : await pages.Scope.GetCurrentAsync(token).ConfigureAwait(false);
        if (pages.Scope is not null && (scope is null || string.IsNullOrWhiteSpace(scope.Principal) ||
            string.IsNullOrWhiteSpace(scope.Store) || string.IsNullOrWhiteSpace(scope.PolicyVersion)))
            throw new UnauthorizedAccessException("The current query scope is unavailable.");
        // Only the implicit local identities are immutable. Always resolve a live scope,
        // current endpoint, principal and store before accepting a bookmark.
        var principalId = scope?.Principal ?? context?.PagePrincipal ?? endpoint;
        var storeId = scope?.Store ?? context?.PageStore ?? endpoint;
        var principal = principalId is null ? LocalPrincipal : QueryFingerprint.Hash(principalId);
        var store = storeId is null ? owner.Store : QueryFingerprint.Hash(storeId);
        var bound = QueryFingerprint.Hash(owner.Id, endpoint, repository.RunningVersion, principal, store, scope?.PolicyVersion,
            plan.Fingerprint, binding.Values, maximumCandidates.ToString(System.Globalization.CultureInfo.InvariantCulture),
            allowApproximate ? "approximate-allowed" : "exact", choice.Name, version, inputs.Signature,
            policy.Implementation?.AssemblyQualifiedName, policy.Required ? "required" : "optional",
            choice.Delivery.CheckpointStride.ToString(System.Globalization.CultureInfo.InvariantCulture),
            partitioner?.GetType().AssemblyQualifiedName, partitioner?.Version,
            partitioner is null ? null : choice.Delivery.MaximumItems.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (window is not null && window.Binding != bound)
            throw new QueryContinuationException(ContinuationFailure.Incompatible);

        bool retained = traversal == PageTraversal.RetainedResults;
        if (window?.Checkpoints is not null &&
            (repository is not IPageViewSource view || view.CurrentView() != window.View))
            throw new QueryContinuationException(ContinuationFailure.Stale);
        IReadOnlyList<IMultiIndexResult<T>> rows;
        if (retained && window is not null)
            rows = await ResumeAsync(repository, window, execution, token).ConfigureAwait(false);
        else
            rows = await SelectAsync(repository, query, services, context, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // Rebuild the complete first selection with fresh authorization and page state.
        // Never reinterpret an existing bookmark against a different result set.
        if (execution is { CanReplanAfterRepair: true, ReplanAfterRepair: true })
            return await ExecuteAsync(repository, binding, pageSize, bookmark, consistency, maximumCandidates,
                allowApproximate, resultType, token, settings, pageNumber, allowRecovery: false).ConfigureAwait(false);
        if (window?.Checkpoints is not null && execution.View != window.View)
            throw new QueryContinuationException(ContinuationFailure.Stale);
        if (rows.Count > choice.Delivery.MaximumItems || (execution.HasMore && rows.Count == 0))
            throw new InvalidDataException("The provider returned an invalid page boundary.");
        if (window is not null && !ReferenceEquals(pages.Windows.Find(window.Id), window))
            throw new QueryContinuationException(ContinuationFailure.ExpiredOrEvicted);

        PageWindow? created = null;
        string? next = null, previous = null;
        if (execution.NeedsWindow)
        {
            if (ordered || window is null)
            {
                if (retained && (execution.Selected is null ||
                    (execution.View is null && execution.Selected.Any(h => h.Revision <= 0))))
                    throw new NotSupportedException("This provider cannot retain a committed result view.");
                if (ordered && execution.Boundary is null) throw new InvalidDataException("Missing seek boundary.");
                if (traversal == PageTraversal.SparseCheckpoints && (execution.Checkpoints is null || execution.View is null))
                    throw new InvalidDataException("Missing checkpoint view.");
                created = new(principal, store, bound, choice, execution.Selected ?? [],
                    ordered ? execution.Boundary : null, execution.View, execution.Precision,
                    ordered && execution.HasPrevious ? execution.First : null, execution.Checkpoints, execution.PageEnds);
            }
            var id = (created ?? window!).Id;
            if (execution.HasMore) next = PageToken.Encode(id, ordered ? 0 : execution.NextPosition(rows.Count));
            if (execution.HasPrevious) previous = PageToken.Encode(id, ordered ? 1 : execution.PreviousPosition);
        }
        var diagnostics = Diagnostics(query, choice, execution, cached, window is not null,
            created?.EstimatedBytes ?? window?.EstimatedBytes ?? 0, pages.Plans.Statistics);
        var content = PageContent<T>.From(rows);
        IPage<T> result = binding.Grouped
            ? new MultiIndexPage<T>(content, next, diagnostics, query.Clauses.Length, previous)
            : new QueryPageResult<T>(content, next, diagnostics, previous);
        token.ThrowIfCancellationRequested();
        if (created is not null)
        {
            pages.Windows.Add(created);
            if (token.IsCancellationRequested)
            {
                pages.Windows.Remove(created.Id);
                token.ThrowIfCancellationRequested();
            }
        }
        return result;
    }

    private static QueryPageDiagnostics Diagnostics(MultiIndexQuery<T> query, PageChoice choice, PageExecution work,
        bool cached, bool resumed, long retained, QueryPlanStatistics statistics)
    {
        var shape = work.Plan.Shape;
        var traversal = choice.Delivery.Traversal;
        bool live = traversal is PageTraversal.OrderedSeek or PageTraversal.Positional or PageTraversal.Offset;
        return new()
        {
            Location = work.Location ?? shape.Location,
            Strategy = choice.Name,
            Indexes = string.Join(", ", work.Plan.Properties.Select(p => "Scalar on " + p)
                .Concat(work.RuntimeFilter is null ? [] : new[] { "Implementation scalar index" })
                .Concat(query.Clauses.Select(c => c.ToString()))),
            Reason = traversal == PageTraversal.OrderedSeek ? "Resume at the complete ordering tuple."
                : traversal == PageTraversal.Positional ? "Read by rank in a compatible ordered index."
                : traversal == PageTraversal.Offset ? "Explicit bounded traversal of the matching prefix."
                : traversal == PageTraversal.SparseCheckpoints ? "Resume from a sparse boundary in the same committed view."
                : resumed ? "Reused the original selection and checked the committed view."
                : shape.Branches != 0 ? "Keep the completed selection and evidence across requests."
                : work.RuntimeFilter is not null ? "Filter the sealed implementation index before selecting contract rows."
                : work.UsedPostings ? "Read the selective scalar postings and retain the ordered result."
                : shape.CanSeek ? "Retain the original result for stable reads or the selected policy."
                : "The authorized provider does not expose an ordered cursor for this view.",
            Traversal = choice.Delivery.Traversal,
            IndexStrategies = work.Inputs.Describe(), CombinedFallback = work.CombinedFallback,
            CheckpointCount = work.Checkpoints?.Boundaries.Length ?? 0, SkippedMatches = work.Skipped,
            Consistency = live ? PageConsistency.Live : PageConsistency.Stable,
            Precision = work.Precision, Resumed = resumed, PlanCacheHit = cached, Plans = statistics,
            KeysExamined = work.Keys, RowsRead = work.Rows, Candidates = work.Candidates, ModelCalls = work.ModelCalls,
            QueryEmbeddingCalls = work.QueryCalls, DistanceEvaluations = work.Distances, RankerCalls = work.RankerCalls,
            EntitiesHydrated = Math.Max(work.Hydrated, work.Decoded),
            Frames = work.Frames, BytesTransferred = work.Bytes, RetainedBytes = retained, OrderedIndexBuildRows = work.Built,
            TemplateHits = work.TemplateHits, TemplateMisses = work.TemplateMisses,
            TemplateCompilations = work.TemplateCompilations, TemplateEvictions = work.TemplateEvictions
        };
    }
}
