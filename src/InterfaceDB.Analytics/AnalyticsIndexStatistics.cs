// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Analytics;

/// <summary>
/// Optional estimates for equality filters that usually occur together. Keep one instance
/// per store. Supply representative counts from an already verified set of reports.
/// Only the fraction of the smaller set retained by each field pair is stored.
/// </summary>
public sealed class AnalyticsIndexStatistics<T> : IIndexStatistics where T : class
{
    private readonly ConcurrentDictionary<(string, string), double> _fractions = new(1, 3);

    /// <summary>
    /// Replace a measurement using counts for the two filters separately and together.
    /// Supply counts for the same population. An empty input withdraws the estimate.
    /// No repository reads or additional reporting subscriptions are performed.
    /// </summary>
    public void SetEqualityOverlap(string first, string second, long firstCount, long secondCount, long bothCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(first);
        ArgumentException.ThrowIfNullOrWhiteSpace(second);
        if (first == second) throw new ArgumentException("Choose two different dimensions.", nameof(second));
        AnalyticsModel<T>.RequireExactDimension(first);
        AnalyticsModel<T>.RequireExactDimension(second);
        ArgumentOutOfRangeException.ThrowIfNegative(firstCount);
        ArgumentOutOfRangeException.ThrowIfNegative(secondCount);
        long smaller = Math.Min(firstCount, secondCount);
        if (bothCount < 0 || bothCount > smaller) throw new ArgumentOutOfRangeException(nameof(bothCount));
        var pair = Key(first, second);
        if (smaller == 0) _fractions.TryRemove(pair, out _);
        else _fractions[pair] = (double)bothCount / smaller;
    }

    public int? EstimateIntersection(in IndexIntersection intersection)
    {
        if (intersection.Contract != typeof(T) || intersection.LeftKind != IndexPredicateKind.Equality ||
            intersection.RightKind != IndexPredicateKind.Equality ||
            !_fractions.TryGetValue(Key(intersection.LeftPath, intersection.RightPath), out double fraction))
            return null;

        int smaller = Math.Min(intersection.LeftCount, intersection.RightCount);
        return (int)Math.Round(smaller * fraction);
    }

    private static (string, string) Key(string a, string b) => string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);
}
