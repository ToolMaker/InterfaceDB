// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Indexes;

internal sealed partial class PlacedIndex<TSource, TEntry>
{
    private bool _validationRequired;

    // The private destination is never the source of truth. The caller holds the
    // source publication open from before preparation through the commit decision.
    // Searches already in flight recheck both endpoints before delivering any rows.
    private async ValueTask StageAsync(IReadOnlyList<PlacementMutation<TSource>> mutations, CancellationToken token)
    {
        _projection.Authorize(_sourceContext, null);
        _entryContext.ValidateRead();
        await _refresh.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_origin.Capture() is not null || Volatile.Read(ref _validationRequired)) throw Moved();
            var prior = _current ?? throw Moved();
            if (_local is not null && _local.Capture() != prior.Target) throw Moved();
            var cursor = prior.Cursor;
            if (_remote is not null)
            {
                var before = await _remote.ReadDeltaAsync(cursor, [], token).ConfigureAwait(false);
                if (Changed(before)) throw Moved();
                cursor = before.Cursor;
            }

            var work = new Repair(this, false, false);
            for (var offset = 0; offset < mutations.Count; offset += 32)
            {
                var keys = new string[Math.Min(32, mutations.Count - offset)];
                for (var i = 0; i < keys.Length; i++) keys[i] = mutations[offset + i].Key;
                await foreach (var row in _entries.SearchManyAsync(AnyKey(keys), token).ConfigureAwait(false))
                    work.Include(row);
            }

            // A missing row is a deletion. Repair removes the old entry if it exists.
            for (var i = 0; i < mutations.Count; i++)
            {
                var item = mutations[i];
                if (item.Row is not null)
                    work.Project(item.Row, item.Key, item.Revision);
            }

            if (_local is not null && _local.Capture() != prior.Target) throw Moved();
            await work.ApplyAsync(token).ConfigureAwait(false);
            if (_remote is not null && work.Wrote)
            {
                var applied = await _remote.ReadDeltaAsync(cursor, [], token).ConfigureAwait(false);
                // The first write to an empty store may establish a fresh cursor.
                // A later reset cannot prove that unrelated entries remained unchanged.
                if (applied.IsSnapshot && _count != 0) throw Moved();
                work.VerifyRemote(applied);
                cursor = applied.Cursor;
            }
            long? target = null;
            if (_local is not null)
            {
                target = _local.Capture() ?? throw Moved();
                var changed = target != prior.Target;
                if (changed != work.Wrote) throw Moved();
            }
            token.ThrowIfCancellationRequested();

            // The source stamp advances only after its write succeeds.
            _count = work.Total;
            _current = prior with { Target = target, Cursor = cursor };
        }
        catch
        {
            _current = null;
            throw;
        }
        finally { _refresh.Release(); }
    }

    // A failed or uncertain source commit forces a fresh inventory. The decision
    // never blocks on a reader or races an unsynchronized write to the receipt.
    private void DecideStage(bool committed)
    {
        if (!committed)
        {
            Volatile.Write(ref _validationRequired, true);
            return;
        }
        // Avoid reading and projecting the same records on the next search. A race
        // with a reader merely costs the usual incremental verification.
        if (!_refresh.Wait(0)) return;
        try
        {
            if (_current is { } prior && _changes.AcknowledgePrepared(prior.Source))
                _current = prior with { Source = prior.Source + 1 };
        }
        finally { _refresh.Release(); }
    }

    private void InvalidateUnverifiedView()
    {
        if (!Volatile.Read(ref _validationRequired)) return;
        _current = null;
        Volatile.Write(ref _validationRequired, false);
    }
}
