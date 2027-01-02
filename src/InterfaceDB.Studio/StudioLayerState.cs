// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

global using InterfaceDB.Engine.Caching;
global using InterfaceDB.Repositories.Reporting;

namespace InterfaceDB.Tools.Designer.Workspace;

/// <summary>Per-workspace viewing choices. No values, credentials or database configuration are persisted.</summary>
public sealed class StudioLayerState(StudioLayerInfo info)
{
    public StudioLayerInfo Info { get; } = info;
    public CacheRead Records { get; set; } = info.DefaultRecordRead;
    public GroupQuery? Group { get; set; }
    public CacheRead Reports { get; set; } = info.DefaultReportRead;
    public StudioReportRead? Report { get; set; }

    public string GroupLabel => Group is not { } group ? "Group" :
        (group.Operation == GroupOperation.Count ? "Count" : $"{group.Operation} of {group.Measure}") + $" by {group.Dimension}";

    public static string ModeLabel(CacheRead read) => read switch
    {
        CacheRead.CacheOnly => "Cache only",
        CacheRead.ReadThrough => "Read through",
        CacheRead.Refresh => "Refresh",
        _ => "Bypass"
    };

    public static string Origin(StudioReadSource source, DateTimeOffset? time) => source switch
    {
        StudioReadSource.Cache => "Memory hit",
        StudioReadSource.Repository => "Repository",
        StudioReadSource.Miss => "Not cached",
        StudioReadSource.Changed => "Data changed",
        _ => "Report limit reached"
    } + (time is { } at ? $" · {at.ToLocalTime():HH:mm:ss}" : "");

    public static string Issue(StudioReadSource source) => source switch
    {
        StudioReadSource.Miss => "No current entry is in memory. Load from the repository to fill this cache.",
        StudioReadSource.Changed => "A complete snapshot is unavailable. Retry when the data is stable.",
        _ => "The result exceeds the host’s limit. No partial totals are shown."
    };
}

public enum StudioLayerEditor { Overview, Records, Group }
