// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories;

/// <summary>Ephemeral state only. Retained windows never own entities, an access grant or a transport lease.</summary>
public interface IPageWindowStore
{
    void Add(PageWindow window);
    PageWindow? Find(Guid id);
    void Remove(Guid id);
}

/// <summary>Hit, estimated resident byte and window limits. All dimensions are enforced independently.</summary>
public sealed record PageQuota(int Hits, long Bytes, int Windows);

public sealed record PageWindowLimits
{
    public TimeSpan Lifetime { get; init; } = TimeSpan.FromMinutes(2);
    public PageQuota Result { get; init; } = new(50_000, 16L << 20, 1);
    public PageQuota Principal { get; init; } = new(100_000, 32L << 20, 64);
    public PageQuota Store { get; init; } = new(250_000, 64L << 20, 256);
    public PageQuota Global { get; init; } = new(500_000, 128L << 20, 1024);
}

public readonly record struct PageWindowStatistics(int Windows, long Hits, long Bytes, long Evictions, long Expirations);
