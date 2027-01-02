// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Development.Benchmarks.ObjectDatabases;

namespace InterfaceDB.Development.Benchmarks.Transactions.ProductionGate;

internal sealed class ObjectComparisonGateStore(string path, IObjectComparisonEngine engine)
    : IProductionGateStore, IBatchInsertGateStore, IExistenceGateStore, IComparisonIndexProbe, IOrdinalStringGateStore
{
    private IObjectComparisonStore<GateRecord>? _database;
    private IObjectComparisonStore<GateRecord> Database =>
        _database ?? throw new InvalidOperationException("Object database is closed.");

    public string EngineName => engine.Name;
    public string CacheModeName => engine.Storage;
    public string DurabilityModeName => engine.Durability;

    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_database is not null) throw new InvalidOperationException("Object database already open.");
        _database = await engine.OpenAsync<GateRecord>(path,
            static (id, name, age, role, content, revision) => new(id, name, age, role, content, revision));
    }

    public async ValueTask ReopenAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await DisposeAsync();
        await InitializeAsync(cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _database, null)?.Dispose();
        return ValueTask.CompletedTask;
    }

    public ValueTask SeedAsync(IReadOnlyList<GateRecord> records, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Database.InsertAsync(records);
    }

    public ValueTask InsertAsync(GateRecord record, CancellationToken cancellationToken = default) =>
        SeedAsync([record], cancellationToken);

    public ValueTask InsertBatchAsync(GateRecord[] records, CancellationToken token = default) =>
        SeedAsync(records, token);

    public ValueTask<bool> UpdateAsync(GateRecord record, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The local SQL workload edits by ID, including its revision-zero warmup.
        return Database.UpdateAsync([record], EditCondition.ExistingKey);
    }

    public ValueTask<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Database.DeleteAsync(id, expectedRevision: null);
    }

    public ValueTask<Func<ValueTask<bool>>> PrepareExistenceProbeAsync(string id) =>
        ValueTask.FromResult<Func<ValueTask<bool>>>(() => ValueTask.FromResult(Database.Exists(id)));

    public ValueTask<Dictionary<string, GateRecord>> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Database.Read(ObjectQuery.All, "").ToDictionary(row => row.Id, StringComparer.Ordinal));
    }

    public ValueTask<GateQueryResult> QueryAsync(GateQueryKind kind, string exactId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Query(kind switch
        {
            GateQueryKind.Exact => ObjectQuery.Exact,
            GateQueryKind.Range => ObjectQuery.Range,
            GateQueryKind.Prefix => ObjectQuery.Prefix,
            GateQueryKind.Suffix => ObjectQuery.Suffix,
            GateQueryKind.Contains => ObjectQuery.Contains,
            GateQueryKind.BroadConjunction => ObjectQuery.Conjunction,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        }, exactId);
    }

    public ValueTask<GateQueryResult> QueryOrdinalAsync(GateQueryKind kind) => Query(kind switch
    {
        GateQueryKind.Prefix => ObjectQuery.OrdinalPrefix,
        GateQueryKind.Suffix => ObjectQuery.OrdinalSuffix,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    }, "");

    private ValueTask<GateQueryResult> Query(ObjectQuery query, string id)
    {
        var rows = Database.Read(query, id);
        long checksum = 0;
        foreach (var row in rows) checksum += row.MaterializedChecksum;
        return ValueTask.FromResult(new GateQueryResult(rows.Count, checksum));
    }

    public ValueTask<(bool SecondaryIndexes, string Evidence)> ProbeIndexesAsync()
    {
        var report = Database.Inspect();
        var indexes = report.Fields.ToHashSet(StringComparer.Ordinal);
        if (!indexes.SetEquals(["Id", "Name", "Age", "Role", "Content", "Revision"]))
            throw new InvalidDataException("Object comparison requires all six indexed fields.");
        return ValueTask.FromResult((true, string.Join(", ", report.Fields)));
    }

    public Dictionary<string, string> ExplainStringQueries() => new(Database.Inspect().AccessPaths);

    public GateStorageStats GetStorageStats()
    {
        var files = Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Select(p => new FileInfo(p)).ToList();
        return new GateStorageStats(files.Sum(f => f.Length), files.Count);
    }
}
