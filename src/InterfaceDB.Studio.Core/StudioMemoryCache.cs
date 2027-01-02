// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Tools.Designer.Workspace;

public sealed record StudioCacheKey(string Alias, string Authority, string User, string? Membership,
    string? MembershipValue, Guid Repository, Guid Snapshot, int? Offset, GroupQuery? Query) : CacheKey
{
    public Guid? MemorySnapshot { get; init; }
    public override string ToString() => Alias;
}

internal static class StudioCaches
{
    private static StudioCell Copy(StudioCell cell) => cell.Members is null ? cell :
        cell with { Members = cell.Members.Select(Copy).ToArray() };
    private static int Units(StudioCell c) => 32 + c.Name.Length + (c.Value?.Length ?? 0) + (c.Members?.Sum(Units) ?? 0);
    public static ICache<StudioPage> Pages(TimeProvider time) =>
        new BoundedMemoryCache<StudioPage>(time, 64, 1_000_000,
            p => p with { Rows = p.Rows.Select(row => new StudioRow(row.Cells.Select(Copy).ToArray())).ToArray() },
            p => 1 + p.Rows.Sum(r => r.Cells.Sum(Units)));
    public static ICache<GroupResult> Reports(TimeProvider time) =>
        new BoundedMemoryCache<GroupResult>(time, 128, 250_000,
            r => r with { Rows = [.. r.Rows] }, r => 1 + r.Rows.Sum(v => 32 + (v.Label?.Length ?? 0)));
}
