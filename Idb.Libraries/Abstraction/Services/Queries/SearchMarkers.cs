// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Repositories;

/// <summary>Database expression markers only. Calling these methods from an ordinary delegate is an error.</summary>
public static class SearchMarkers
{
    public static bool SimilarTo(this string? property, string text) => throw Marker();
    public static bool SimilarTo(this string? property, string text, int nearest) => throw Marker();
    public static bool FullText(this string? property, string text) => throw Marker();
    public static bool FullText(this string? property, string text, WordMatch match) => throw Marker();

    private static NotSupportedException Marker() =>
        new("Use this search marker inside an InterfaceDB repository expression.");
}
