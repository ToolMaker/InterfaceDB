// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;

namespace InterfaceDB.Engine.Indexes;

/// <summary>
/// Provider-facing probes and filter validation against the actual search index catalog.
/// </summary>
public static class SearchIndexMetadata
{
    public static bool HasIndexes(Type contractType) =>
        SearchIndexDiscovery.Discover(contractType).Count != 0;

    /// <summary>
    /// Enforces the same indexed-property boundary for a provider or decorator as the built-in engine.
    /// Constants, captured values and unfiltered enumeration are allowed. No user predicate is executed.
    /// </summary>
    /// <exception cref="ArgumentException">A row member has no declared index, or the row escapes inspection.</exception>
    public static void ValidateFilter<TContract, TRow>(Expression<Func<TRow, bool>> predicate) where TRow : TContract
        => IndexedFilter<TContract, TRow>.Validate(predicate);
}
