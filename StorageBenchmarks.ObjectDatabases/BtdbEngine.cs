// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using BTDB.KVDBLayer;
using BTDB.ODBLayer;

namespace InterfaceDB.Development.Benchmarks.ObjectDatabases;

public sealed class BtdbEngine : IObjectComparisonEngine
{
    public string Name => "BTDB";
    public string Storage => "On-disk B-tree, snapshot readers";
    public string Durability => "DurableTransactions, one commit per call, no deferred batch";
    public IReadOnlyList<Assembly> Assemblies => [typeof(ObjectDB).Assembly];

    public async ValueTask<IObjectComparisonStore<T>> OpenAsync<T>(string path, Materialize<T> create)
        where T : IComparisonRow
    {
        Directory.CreateDirectory(path);
        var files = new OnDiskFileCollection(path);
        BTreeKeyValueDB? tree = null;
        var database = new ObjectDB();
        try
        {
            tree = new BTreeKeyValueDB(files) { DurableTransactions = true };
            database.Open(tree, dispose: false);
            await database.InitializeRelations([typeof(IBenchmarkRows)]).ConfigureAwait(false);
            return new BtdbStore<T>(database, tree, files, create);
        }
        catch
        {
            try { database.Dispose(); }
            finally
            {
                try { tree?.Dispose(); }
                finally { files.Dispose(); }
            }
            throw;
        }
    }
}

// BTDB.SourceGenerator supplies relation methods and metadata for this schema.
public sealed class BtdbRow
{
    [PrimaryKey(1)] public string Id { get; set; } = "";
    [SecondaryKey(nameof(Name))] public string Name { get; set; } = "";
    [SecondaryKey(nameof(Age))] public int Age { get; set; }
    [SecondaryKey(nameof(Role))] public string Role { get; set; } = "";
    [SecondaryKey(nameof(Content))] public string Content { get; set; } = "";
    [SecondaryKey(nameof(Revision))] public long Revision { get; set; }
}

public interface IBenchmarkRows : IRelation<BtdbRow>
{
    bool Insert(BtdbRow item);
    void Update(BtdbRow item);
    bool RemoveById(string id);
    bool Contains(string id);
    BtdbRow? FindByIdOrDefault(string id);
    IEnumerable<BtdbRow> ListByAge(AdvancedEnumeratorParam<int> age);
    IEnumerable<BtdbRow> ScanByName(Constraint<string> name);
    IEnumerable<BtdbRow> ScanByRole(Constraint<string> role);
    IEnumerable<BtdbRow> ScanByContent(Constraint<string> content);
    IEnumerable<BtdbRow> ListByRevision(AdvancedEnumeratorParam<long> revision);
}

internal sealed class BtdbStore<T>(IObjectDB database, IKeyValueDB tree, IFileCollection files,
    Materialize<T> create) : IObjectComparisonStore<T> where T : IComparisonRow
{
    private static readonly AdvancedEnumeratorParam<int> Range = new(EnumerationOrder.Ascending,
        Fixture.MinimumAge, KeyProposition.Included, default, KeyProposition.Ignored);

    public bool Exists(string id)
    {
        using var transaction = database.StartReadOnlyTransaction();
        return transaction.GetRelation<IBenchmarkRows>().Contains(id);
    }

    public List<T> Read(ObjectQuery query, string id)
    {
        using var transaction = database.StartReadOnlyTransaction();
        var table = transaction.GetRelation<IBenchmarkRows>();
        if (query == ObjectQuery.Exact)
            return table.FindByIdOrDefault(id) is { } row ? [Copy(row)] : [];

        IEnumerable<BtdbRow> matches = query switch
        {
            ObjectQuery.Range => table.ListByAge(Range),
            ObjectQuery.Conjunction => table.ScanByRole(Constraint.String.Exact(Fixture.Student))
                .Where(row => row.Age >= Fixture.StudentAge),
            ObjectQuery.OrdinalPrefix => table.ScanByName(Constraint.String.StartsWith(Fixture.Prefix)),
            ObjectQuery.OrdinalSuffix => table.ScanByName(Constraint.String.EndsWith(Fixture.Suffix)),
            ObjectQuery.Contains => table.ScanByContent(Constraint.String.Contains(Fixture.Needle)),
            ObjectQuery.Prefix => table.Where(row => row.Name.StartsWith(Fixture.Prefix)),
            ObjectQuery.Suffix => table.Where(row => row.Name.EndsWith(Fixture.Suffix)),
            ObjectQuery.All => table,
            _ => throw new ArgumentOutOfRangeException(nameof(query))
        };
        return matches.Select(Copy).ToList();
    }

    private T Copy(BtdbRow row) => create(row.Id, row.Name, row.Age, row.Role, row.Content, row.Revision);

    public async ValueTask InsertAsync(IReadOnlyList<T> rows)
    {
        using var transaction = await database.StartWritingTransaction().ConfigureAwait(false);
        var table = transaction.GetRelation<IBenchmarkRows>();
        foreach (var row in rows)
        {
            var inserted = table.Insert(new BtdbRow
            {
                Id = row.Id, Name = row.Name, Age = row.Age,
                Role = row.Role, Content = row.Content, Revision = row.Revision
            });
            if (!inserted) throw new InvalidDataException("Duplicate benchmark key.");
        }
        transaction.Commit();
    }

    public async ValueTask<bool> UpdateAsync(IReadOnlyList<T> rows, EditCondition condition)
    {
        using var transaction = await database.StartWritingTransaction().ConfigureAwait(false);
        var table = transaction.GetRelation<IBenchmarkRows>();
        foreach (var row in rows)
        {
            var stored = table.FindByIdOrDefault(row.Id);
            // Disposing without a commit rolls back earlier edits in this same batch.
            if (stored is null || !Fixture.Allows(stored.Revision, row.Revision, condition)) return false;
            stored.Name = row.Name;
            stored.Age = row.Age;
            stored.Role = row.Role;
            stored.Content = row.Content;
            stored.Revision = row.Revision;
            table.Update(stored);
        }
        transaction.Commit();
        return true;
    }

    public async ValueTask<bool> DeleteAsync(string id, long? expectedRevision)
    {
        using var transaction = await database.StartWritingTransaction().ConfigureAwait(false);
        var table = transaction.GetRelation<IBenchmarkRows>();
        if (expectedRevision.HasValue && table.FindByIdOrDefault(id)?.Revision != expectedRevision) return false;
        if (!table.RemoveById(id)) return false;
        transaction.Commit();
        return true;
    }

    public IndexInspection Inspect()
    {
        using var transaction = database.StartReadOnlyTransaction();
        if (!tree.DurableTransactions) throw new InvalidDataException("BTDB hard flush was disabled.");
        var table = transaction.GetRelation<IBenchmarkRows>();
        var ids = table.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0 || ids.Count != table.Count || !table.Contains(ids.First()))
            throw new InvalidDataException("Invalid BTDB primary index.");

        Check(table.ListByAge(new()));
        Check(table.ScanByName(Constraint.String.Any));
        Check(table.ScanByRole(Constraint.String.Any));
        Check(table.ScanByContent(Constraint.String.Any));
        Check(table.ListByRevision(new()));
        return new(["Id", "Name", "Age", "Role", "Content", "Revision"], new Dictionary<string, string>
        {
            ["Exact"] = "Primary key", ["Range"] = "Age lower bound",
            ["Conjunction"] = "Role equality and age filter", ["OrdinalPrefix"] = "Name prefix",
            ["OrdinalSuffix"] = "Name index scan", ["Contains"] = "Content index scan",
            ["Prefix"] = "Culture-sensitive scan", ["Suffix"] = "Culture-sensitive scan"
        });

        void Check(IEnumerable<BtdbRow> rows)
        {
            var remaining = new HashSet<string>(ids, StringComparer.Ordinal);
            foreach (var row in rows)
                if (!remaining.Remove(row.Id)) throw new InvalidDataException("Unexpected BTDB index entry.");
            if (remaining.Count != 0) throw new InvalidDataException("Incomplete BTDB index.");
        }
    }

    public void Dispose()
    {
        try { database.Dispose(); }
        finally
        {
            try { tree.Dispose(); }
            finally { files.Dispose(); }
        }
    }
}
