// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Development.Benchmarks.ObjectDatabases;

namespace InterfaceDB.Development.Benchmarks.Transactions.ProductionGate;

internal static class ObjectComparisonChecks
{
    public static async Task VerifyAsync(string scratch)
    {
        IObjectComparisonEngine[] engines = [new BtdbEngine(), new VeloxEngine()];
        foreach (var engine in engines)
        {
            var path = Path.Combine(scratch, engine.Name);
            if (Directory.Exists(path)) throw new IOException("Expected a fresh comparison directory.");
            var original = Enumerable.Range(0, 200).Select(i => GateRecord.Create(i)).ToArray();
            var winner = original[^1] with { Age = 81, Content = "winner", Revision = 1 };
            var edits = original.Select(r => r with { Age = 33, Content = "edit", Revision = 1 }).ToArray();
            try
            {
                using (var store = await OpenAsync())
                {
                    await store.InsertAsync(original);
                    Require(await store.UpdateAsync([winner], EditCondition.NextRevision), "initial edit");
                    Require(!await store.UpdateAsync(edits, EditCondition.NextRevision), "stale last row");
                    Require(!await store.DeleteAsync(winner.Id, 0), "stale delete");
                    original[^1] = winner;
                    VerifyContents(store, original);
                }
                using (var store = await OpenAsync())
                {
                    VerifyContents(store, original);
                    edits[^1] = edits[^1] with { Revision = 2 };
                    Require(await store.UpdateAsync(edits, EditCondition.NextRevision), "fresh retry");
                    Require(store.Read(ObjectQuery.Range, "").Count == 0, "updated age index");
                    for (int i = 0; i < 8; i++)
                    {
                        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var a = edits[i] with { Content = "first", Revision = 2 };
                        var b = a with { Content = "second" };
                        async Task<bool> Edit(GateRecord candidate)
                        {
                            await start.Task;
                            return await store.UpdateAsync([candidate], EditCondition.NextRevision);
                        }
                        var race = Task.WhenAll(Edit(a), Edit(b));
                        start.SetResult();
                        var accepted = await race;
                        Require(accepted[0] != accepted[1], "exactly one conditional edit must win");
                        edits[i] = accepted[0] ? a : b;
                        Require(store.Read(ObjectQuery.Exact, a.Id).Single() == edits[i], "winning content");
                        Require(!await store.UpdateAsync([accepted[0] ? b : a], EditCondition.NextRevision),
                            "loser cannot overwrite the winner");
                    }
                    Require(await store.DeleteAsync(winner.Id, 2), "conditional delete");
                }
                using (var store = await OpenAsync())
                {
                    VerifyContents(store, edits[..^1]);
                    Require(!store.Exists(winner.Id), "deleted key returned after reopen");
                }
            }
            finally
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }

            ValueTask<IObjectComparisonStore<GateRecord>> OpenAsync() => engine.OpenAsync<GateRecord>(path,
                static (id, name, age, role, content, revision) => new(id, name, age, role, content, revision));

            void VerifyContents(IObjectComparisonStore<GateRecord> store, GateRecord[] expected)
            {
                var rows = store.Read(ObjectQuery.All, "").OrderBy(r => r.Id, StringComparer.Ordinal);
                Require(rows.SequenceEqual(expected), "record set after edit, rollback or reopen");
                Require(store.Inspect().Fields.Length == 6, "index coverage");
            }

            void Require(bool valid, string label)
            {
                if (!valid) throw new InvalidDataException($"{engine.Name} failed {label}.");
            }
        }
    }
}
