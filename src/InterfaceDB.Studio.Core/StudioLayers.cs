// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

global using InterfaceDB.Engine.Caching;
global using InterfaceDB.Repositories.Reporting;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Tools.Designer.Workspace;

/// <summary>Extra read operations. Clients without this capability retain the original catalogue and page API.</summary>
public interface IStudioLayerClient
{
    ValueTask<StudioLayerInfo[]> DescribeLayersAsync(CancellationToken token = default);
    ValueTask<StudioPageRead> ReadRecordsAsync(string alias, int offset, CacheRead mode, CancellationToken token = default);
    ValueTask<StudioReportRead> ReadReportAsync(string alias, GroupQuery group, CacheRead mode, CancellationToken token = default);
}

public interface IStudioLayerHost
{
    StudioLayerInfo[] DescribeLayers(AuthenticatedIdentity identity);
    ValueTask<StudioPageRead> ReadRecordsAsync(AuthenticatedIdentity identity, string alias, int offset,
        CacheRead mode, CancellationToken token = default);
    ValueTask<StudioReportRead> ReadReportAsync(AuthenticatedIdentity identity, string alias, GroupQuery group,
        CacheRead mode, CancellationToken token = default);
}

public enum StudioReadSource { Repository, Cache, Miss, Limit, Changed }

/// <summary>Host-owned registration for a single named repository. Only expose a complete source for grouping.
/// SnapshotId must change for each dataset, replacement, edit and authorization change. Return null during
/// writes, incomplete recovery or when a consistent snapshot is unavailable. Never use a login token as an id.</summary>
public sealed record StudioLayerOptions
{
    public Func<AuthenticatedIdentity, Guid?>? SnapshotId { get; init; }
    public bool AllowRecordCache { get; init; }
    public bool AllowReportCache { get; init; }
    public CacheRead DefaultRecordRead { get; init; } = CacheRead.Bypass;
    public CacheRead DefaultReportRead { get; init; } = CacheRead.Bypass;
    public string[] Dimensions { get; init; } = [];
    public string[] Measures { get; init; } = [];
    public int MaximumRows { get; init; } = 10_000;
    public int MaximumGroups { get; init; } = 100;
    public int LifetimeSeconds { get; init; } = 60;
}

/// <summary>Only safe display choices cross the wire. Internal keys and snapshot identities stay on the host.</summary>
public sealed record StudioLayerInfo(string Alias, RepositoryPlacement Mode, StorageObjectCacheMode? ObjectCache,
    bool RecordCache, bool ReportCache, string[] Dimensions, string[] Measures, int LifetimeSeconds,
    CacheRead DefaultRecordRead = CacheRead.Bypass, CacheRead DefaultReportRead = CacheRead.Bypass)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public MemoryWriteMode? MemoryWrites { get; init; }

    public static bool ValidDefault(CacheRead mode, bool allowed) =>
        mode == CacheRead.Bypass || (allowed && mode is CacheRead.ReadThrough or CacheRead.CacheOnly);
}
public sealed record StudioPageRead(StudioReadSource Source, DateTimeOffset? CapturedAt, StudioPage? Page);
public sealed record StudioReportRead(StudioReadSource Source, DateTimeOffset? CapturedAt, GroupResult? Result);
