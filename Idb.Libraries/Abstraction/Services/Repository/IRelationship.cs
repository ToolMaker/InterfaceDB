// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Relationships;

/// <summary>A named, read-only equality relationship between two independent registrations.
/// Results describe a validated read window and have no implicit order.</summary>
public interface IRelationship<TSource, TTarget, TKey>
    where TSource : class, IStoredContract<TSource>
    where TTarget : class, IStoredContract<TTarget>
{
    RelationshipDefinition Definition { get; }
    RelationshipSource<TSource, TTarget, TKey> Source { get; }
    RelationshipTarget<TTarget> Target { get; }

    /// <summary>Return every matching pair, including multiple targets with the same value.</summary>
    IAsyncEnumerable<RelationshipMatch<TSource, TTarget>> JoinAsync(
        Expression<Func<TSource, bool>>? sourceFilter = null,
        Expression<Func<TTarget, bool>>? targetFilter = null,
        CancellationToken cancellationToken = default);

    /// <summary>Project direct scalar properties from both endpoints. The built-in implementation
    /// checks each selected path before reading rows. Use a scalar, anonymous type or constructor
    /// with direct scalar arguments. The selector cannot receive an entire entity.</summary>
    IAsyncEnumerable<TResult> SelectRelatedAsync<TResult>(
        Expression<Func<TSource, TTarget, TResult>> selector,
        Expression<Func<TSource, bool>>? sourceFilter = null,
        Expression<Func<TTarget, bool>>? targetFilter = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This relationship does not support checked projections.");

    /// <summary>Return each qualifying source record once if at least one target matches.</summary>
    IAsyncEnumerable<TSource> WhereRelatedAsync(
        Expression<Func<TSource, bool>>? sourceFilter = null,
        Expression<Func<TTarget, bool>>? targetFilter = null,
        CancellationToken cancellationToken = default);

    /// <summary>Plan and validate this read. May initialize repositories or build a private index.
    /// Estimates are upper bounds before final predicate checks. A missing estimate means a scan.</summary>
    ValueTask<RelationshipPlan> ExplainAsync(
        Expression<Func<TSource, bool>>? sourceFilter = null,
        Expression<Func<TTarget, bool>>? targetFilter = null,
        CancellationToken cancellationToken = default);
}

public readonly record struct RelationshipMatch<TSource, TTarget>(TSource Source, TTarget Target);

public sealed record RelationshipDefinition(
    string Name, string Source, Type SourceContract, string SourcePath,
    string Target, Type TargetContract, string TargetPath, Type KeyType);

public enum RelationshipStrategy { FilteredHash, SourceFirst, TargetFirst }

public enum RelationshipKeyAccess { ExistingIndex, InMemoryIndex, Scan, FileSnapshot, AuthorizedSnapshot }

public sealed record RelationshipEstimate(
    RelationshipKeyAccess Access, int? Candidates, int? Total, bool FilterIndexed);

public sealed record RelationshipPlan(
    RelationshipStrategy Strategy, RelationshipEstimate Source, RelationshipEstimate Target,
    int? SourceKeysToRead, int? TargetKeysToRead, int Attempts);

/// <summary>Optional keyed planner. It chooses the order of authorized reads and has no access to records.</summary>
public interface IRelationshipPlanner
{
    RelationshipStrategy Choose(RelationshipEstimate source, RelationshipEstimate target);
}

/// <summary>Optional keyed policy. Required for remote snapshots. Approve the relationship and BOTH reads for one common
/// scope, or return null. This is required for contracts declaring storage access claims.</summary>
public interface IRelationshipAccessPolicy
{
    ValueTask<RelationshipAccess?> AuthorizeAsync(
        RelationshipDefinition relationship, CancellationToken cancellationToken);
}

/// <summary>Use an opaque identity that changes when the actor or permission boundary changes.
/// Supply exactly one trusted value for every ownership claim declared by both contracts.</summary>
public sealed record RelationshipAccess(string ScopeIdentity, IReadOnlyDictionary<string, string>? Claims = null);
