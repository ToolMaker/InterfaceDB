// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Engine.Indexes;

public interface IAsyncMultiIndexEnumerable<T> : IAsyncEnumerable<IMultiIndexResult<T>>
{
    SearchIndexMode RequestedIndexes { get; }
    /// <summary>Describes the selected path without including search literals.</summary>
    string Plan { get; }
}

public interface IMultiIndexResult<out T>
{
    T Entity { get; }
    IReadOnlyList<IndexMatch> Matches { get; }
    int? Rank { get; }
    double? Score { get; }
}

/// <summary>Zero-based clause ID and optional one-based native rank. Higher cosine is
/// better. Lower Euclidean distance is better. Native scores never imply a combined rank.</summary>
public sealed record IndexMatch(int Clause, string Property, SearchIndexMode Mode,
    double? NativeScore = null, int? NativeRank = null, VectorMetric? Metric = null);

/// <summary>Only authorized evidence reaches a ranker. Return one finite score per
/// candidate, in input order. Greater scores come first. No ranker is installed by default.</summary>
public interface IMultiIndexRanker
{
    /// <summary>Change this when the ranking model changes. Continuations bind to this revision.</summary>
    string Version => GetType().AssemblyQualifiedName!;
    IReadOnlyList<double> Score(IReadOnlyList<IReadOnlyList<IndexMatch>> candidates, CancellationToken cancellationToken);
}

public sealed record MultiIndexGroups<T>(IReadOnlyList<IMultiIndexResult<T>> Combined,
    IReadOnlyList<IMultiIndexResult<T>> Exact, IReadOnlyList<IMultiIndexResult<T>> FullText,
    IReadOnlyList<IMultiIndexResult<T>> Vector);

/// <summary>Provider capability. Implementations preserve their existing read and authorization boundaries.</summary>
public interface IMultiIndexSource<T> where T : class, IStoredContract<T>
{
    IAsyncMultiIndexEnumerable<T> SearchIndexesAsync(MultiIndexQuery<T> query, CancellationToken cancellationToken = default);
}

internal sealed record IndexResult<T>(T Entity, IReadOnlyList<IndexMatch> Matches, int? Rank, double? Score)
    : IMultiIndexResult<T>
{
    public override string ToString() => $"Search result ({Matches.Count} matches)";
}

internal sealed class MultiIndexStream<T>(SearchIndexMode modes, string plan, IAsyncEnumerable<IMultiIndexResult<T>> source)
    : IAsyncMultiIndexEnumerable<T>
{
    public SearchIndexMode RequestedIndexes => modes;
    public string Plan => plan;
    public IAsyncEnumerator<IMultiIndexResult<T>> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        => source.GetAsyncEnumerator(cancellationToken);
}
