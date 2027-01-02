// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using VeloxDB.Embedded;
using VeloxDB.ObjectInterface;
using ScanDirection = VeloxDB.Storage.ScanDirection;

namespace InterfaceDB.Development.Benchmarks.ObjectDatabases;

public sealed class VeloxEngine : IObjectComparisonEngine
{
    public string Name => "VeloxDB";
    public string Storage => "Embedded, memory-resident objects and indexes, persistent log and snapshots";
    public string Durability => "VeloxDB embedded persistence, one commit per call";
    public IReadOnlyList<Assembly> Assemblies =>
        [typeof(VeloxDBEmbedded).Assembly, typeof(ObjectModel).Assembly, typeof(VeloxDB.DatabaseException).Assembly];

    public ValueTask<IObjectComparisonStore<T>> OpenAsync<T>(string path, Materialize<T> create)
        where T : IComparisonRow =>
        ValueTask.FromResult<IObjectComparisonStore<T>>(new VeloxStore<T>(
            new VeloxDBEmbedded(path, [typeof(VeloxRow).Assembly], allowModelUpdate: false), create));
}

// VeloxDB owns the numeric DatabaseObject.Id. The application key is the same
// unique string that every other provider receives, including on point reads.
[DatabaseClass]
[HashIndex("ByKey", true, nameof(Key))]
[SortedIndex("ByAge", false, nameof(Age))]
[SortedIndex("ByName", false, nameof(Name))]
[HashIndex("ByRole", false, nameof(Role))]
[HashIndex("ByContent", false, nameof(Content))]
[SortedIndex("ByRevision", false, nameof(Revision))]
public abstract class VeloxRow : DatabaseObject
{
    [DatabaseProperty] public abstract string Key { get; set; }
    [DatabaseProperty] public abstract string Name { get; set; }
    [DatabaseProperty] public abstract int Age { get; set; }
    [DatabaseProperty] public abstract string Role { get; set; }
    [DatabaseProperty] public abstract string Content { get; set; }
    [DatabaseProperty] public abstract long Revision { get; set; }
}

internal sealed class VeloxStore<T>(VeloxDBEmbedded database, Materialize<T> create)
    : IObjectComparisonStore<T> where T : IComparisonRow
{
    // VeloxDB object models are thread-affine. Never await inside a transaction
    // or let an iterator or database-owned object escape it.
    private static VeloxRow? Find(ObjectModel model, string id)
    {
        var row = model.GetHashIndex<VeloxRow, string>("ByKey").GetObject(id);
        return row?.Key == id ? row : null;
    }

    public bool Exists(string id)
    {
        using var transaction = database.BeginTransaction(TransactionType.Read);
        return Find(transaction.ObjectModel, id) is not null;
    }

    public List<T> Read(ObjectQuery query, string id)
    {
        using var transaction = database.BeginTransaction(TransactionType.Read);
        var model = transaction.ObjectModel;
        if (query == ObjectQuery.Exact)
            return Find(model, id) is { } row ? [Copy(row)] : [];

        IEnumerable<VeloxRow> matches = query switch
        {
            ObjectQuery.Range => model.GetSortedIndex<VeloxRow, int>("ByAge")
                .GetAfterOrEqual(Fixture.MinimumAge, ScanDirection.Forward),
            ObjectQuery.Conjunction => model.GetHashIndex<VeloxRow, string>("ByRole")
                .GetObjects(Fixture.Student).Where(row => row.Role == Fixture.Student && row.Age >= Fixture.StudentAge),
            // The benchmark generates fixed-width ASCII numeric names. The invariant
            // index bounds apply to this fixture only. Still check the ordinal predicate.
            ObjectQuery.OrdinalPrefix => model.GetSortedIndex<VeloxRow, string>("ByName")
                .GetRange(Fixture.Prefix, false, Fixture.PrefixEnd, true, ScanDirection.Forward)
                .Where(row => row.Name.StartsWith(Fixture.Prefix, StringComparison.Ordinal)),
            ObjectQuery.OrdinalSuffix => model.GetAllObjects<VeloxRow>()
                .Where(row => row.Name.EndsWith(Fixture.Suffix, StringComparison.Ordinal)),
            ObjectQuery.Contains => model.GetAllObjects<VeloxRow>()
                .Where(row => row.Content.Contains(Fixture.Needle, StringComparison.Ordinal)),
            ObjectQuery.Prefix => model.GetAllObjects<VeloxRow>().Where(row => row.Name.StartsWith(Fixture.Prefix)),
            ObjectQuery.Suffix => model.GetAllObjects<VeloxRow>().Where(row => row.Name.EndsWith(Fixture.Suffix)),
            ObjectQuery.All => model.GetAllObjects<VeloxRow>(),
            _ => throw new ArgumentOutOfRangeException(nameof(query))
        };
        return matches.Select(Copy).ToList();
    }

    private T Copy(VeloxRow row) => create(row.Key, row.Name, row.Age, row.Role, row.Content, row.Revision);

    public ValueTask InsertAsync(IReadOnlyList<T> rows)
    {
        using var transaction = database.BeginTransaction();
        foreach (var row in rows)
        {
            var stored = transaction.ObjectModel.CreateObject<VeloxRow>();
            stored.Key = row.Id;
            stored.Name = row.Name;
            stored.Age = row.Age;
            stored.Role = row.Role;
            stored.Content = row.Content;
            stored.Revision = row.Revision;
        }
        transaction.Commit();
        return ValueTask.CompletedTask;
    }

    public async ValueTask<bool> UpdateAsync(IReadOnlyList<T> rows, EditCondition condition)
    {
        // Two transactions that read the same version can both abort. Only a
        // fresh check of the original revision can establish that an edit lost.
        const int maxConflictRetries = 7;
        for (int retry = 0; ; retry++)
        {
            try { return TryUpdate(rows, condition); }
            catch (VeloxDB.DatabaseException error) when (retry < maxConflictRetries &&
                condition == EditCondition.NextRevision &&
                error.Detail?.ErrorType is VeloxDB.DatabaseErrorType.Conflict or VeloxDB.DatabaseErrorType.IndexConflict)
            {
                // TryUpdate has disposed the transaction. Retry the whole batch
                // with jitter, keeping the cost inside the caller's elapsed time.
                int maxDelayMs = 1 << Math.Min(retry + 2, 6);
                await Task.Delay(Random.Shared.Next(1, maxDelayMs + 1)).ConfigureAwait(false);
            }
        }
    }

    private bool TryUpdate(IReadOnlyList<T> rows, EditCondition condition)
    {
        using var transaction = database.BeginTransaction();
        foreach (var row in rows)
        {
            var stored = Find(transaction.ObjectModel, row.Id);
            if (stored is null || !Fixture.Allows(stored.Revision, row.Revision, condition))
                return false;
            if (stored.Name != row.Name) stored.Name = row.Name;
            stored.Age = row.Age;
            if (stored.Role != row.Role) stored.Role = row.Role;
            stored.Content = row.Content;
            stored.Revision = row.Revision;
        }
        transaction.Commit();
        return true;
    }

    public ValueTask<bool> DeleteAsync(string id, long? expectedRevision)
    {
        using var transaction = database.BeginTransaction();
        var stored = Find(transaction.ObjectModel, id);
        if (stored is null || expectedRevision.HasValue && stored.Revision != expectedRevision)
            return ValueTask.FromResult(false);
        stored.Delete();
        transaction.Commit();
        return ValueTask.FromResult(true);
    }

    public IndexInspection Inspect()
    {
        using var transaction = database.BeginTransaction(TransactionType.Read);
        var model = transaction.ObjectModel;
        var first = model.GetAllObjects<VeloxRow>().First();
        if (Find(model, first.Key)?.Id != first.Id ||
            !model.GetHashIndex<VeloxRow, string>("ByRole").GetObjects(first.Role).Any(r => r.Id == first.Id) ||
            !model.GetHashIndex<VeloxRow, string>("ByContent").GetObjects(first.Content).Any(r => r.Id == first.Id) ||
            !model.GetSortedIndex<VeloxRow, string>("ByName").GetEqual(first.Name, ScanDirection.Forward).Any(r => r.Id == first.Id) ||
            !model.GetSortedIndex<VeloxRow, int>("ByAge").GetEqual(first.Age, ScanDirection.Forward).Any(r => r.Id == first.Id) ||
            !model.GetSortedIndex<VeloxRow, long>("ByRevision").GetEqual(first.Revision, ScanDirection.Forward).Any(r => r.Id == first.Id))
            throw new InvalidDataException("VeloxDB index lookup failed.");

        return new(["Id", "Name", "Age", "Role", "Content", "Revision"], new Dictionary<string, string>
        {
            ["Exact"] = "Unique string hash index", ["Range"] = "Age lower bound",
            ["Conjunction"] = "Role hash lookup and age filter",
            ["OrdinalPrefix"] = "Name range on ASCII fixture with ordinal check",
            ["OrdinalSuffix"] = "Object scan", ["Contains"] = "Object scan",
            ["Prefix"] = "Culture-sensitive scan", ["Suffix"] = "Culture-sensitive scan"
        });
    }

    public void Dispose() => database.Dispose();
}
