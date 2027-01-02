// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Engine.Storage.Records;

namespace InterfaceDB.Engine.Storage.Resident;

internal sealed partial class ResidentStore<TRecord, TCheckpoint>
{
    public int Count => Current.Records.Count;
    public IReadOnlyList<string> GetKeysSnapshot() => Current.Records.Keys.ToArray();

    public ValueTask<int> CountAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Count);
    }

    public ValueTask<IReadOnlyList<string>> GetKeysSnapshotAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(GetKeysSnapshot());
    }

    public ValueTask<KeyInventory> GetKeyInventoryAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var records = Current.Records;
        var keys = new string[records.Count];
        int i = 0, maximum = 0;
        foreach (var (key, value) in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            keys[i++] = key;
            maximum = Math.Max(maximum, value.Size);
        }
        ThrowIfUnavailable();
        return ValueTask.FromResult(new KeyInventory(keys, maximum));
    }

    private ValueTask<T> Checked<T>(T result)
    {
        ThrowIfUnavailable();
        return ValueTask.FromResult(result);
    }

    public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var root = Current;
        return root.References == 0 ? Checked(root.Get(key, cancellationToken)) : GetPinnedAsync(key, cancellationToken);
    }

    private async ValueTask<byte[]?> GetPinnedAsync(string key, CancellationToken token)
    {
        using var snapshot = Pin();
        return await snapshot.GetAsync(key, token).ConfigureAwait(false);
    }

    public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken = default)
        => Checked(Current.Contains(key, cancellationToken));

    public ValueTask<IReadOnlyList<ResidentRecord>> ReadManyAsync(
        IReadOnlyList<string> keys, CancellationToken cancellationToken = default)
    {
        var root = Current;
        return root.References == 0 ? Checked(root.Many(keys, cancellationToken)) : ReadPinnedAsync(keys, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<ResidentRecord>> ReadPinnedAsync(
        IReadOnlyList<string> keys, CancellationToken token)
    {
        using var snapshot = Pin();
        return await snapshot.ReadManyAsync(keys, token).ConfigureAwait(false);
    }

    public bool FitsReadWindow(ReadOnlySpan<string> keys, int byteBudget, CancellationToken token)
        => Current.Fits(keys, byteBudget, token);

    public ValueTask<IReadOnlyList<ResidentRecord>?> TryReadCompleteWindowAsync(
        ReadOnlyMemory<string> keys, int byteBudget, CancellationToken cancellationToken)
        => Checked(Current.Complete(keys.Span, byteBudget, cancellationToken));

    public IJournalReadSnapshot<ResidentRecord> OpenReadSnapshot() => Pin();

    private Snapshot Pin()
    {
        ThrowIfUnavailable();
        if (Interlocked.Increment(ref _pins) > _options.MaximumPinnedSnapshots)
        {
            Interlocked.Decrement(ref _pins);
            throw new InvalidOperationException("Too many resident snapshots. Dispose completed reads before opening more.");
        }
        try
        {
            lock (_publication)
            {
                var root = Current;
                var references = _references!;
                var snapshot = new Snapshot(this, root, references);
                references.Retain();
                return snapshot;
            }
        }
        catch
        {
            Interlocked.Decrement(ref _pins);
            throw;
        }
    }

    private sealed class Snapshot(ResidentStore<TRecord, TCheckpoint> owner, ResidentRoot root, ReferenceView references) :
        IJournalReadSnapshot<ResidentRecord>, IOrderedJournalWindow<ResidentRecord>, IVerifiedJournalReader
    {
        private ResidentRoot? _root = root;
        private ReferenceView? _physical = references;
        internal ResidentRoot View
        {
            get
            {
                owner.ThrowIfUnavailable();
                return Volatile.Read(ref _root) ?? throw new ObjectDisposedException(nameof(Snapshot));
            }
        }

        public void ThrowIfUnavailable() => _ = View;

        public IReadOnlyList<string> GetKeysSnapshot() => View.Records.Keys.ToArray();

        private ReferenceView Physical => Volatile.Read(ref _physical) ?? throw new ObjectDisposedException(nameof(Snapshot));

        public ValueTask<byte[]?> ReadVerifiedAsync(string key, byte[] candidate, CancellationToken token)
            => FinishAsync(Physical.VerifyAsync(View, key, candidate, token));

        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            var root = View;
            return root.References == 0 ? owner.Checked(root.Get(key, cancellationToken))
                : FinishAsync(Physical.GetAsync(root, key, cancellationToken));
        }

        private async ValueTask<T> FinishAsync<T>(ValueTask<T> read)
        {
            try
            {
                var result = await read.ConfigureAwait(false);
                ThrowIfUnavailable();
                return result;
            }
            catch (Exception error) when (error is IOException or InvalidDataException)
            {
                // Memory-only lookups must not outlive an integrity or I/O
                // failure observed by any view of the same physical journal.
                Interlocked.CompareExchange(ref owner._fault, error, null);
                throw;
            }
        }

        public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken = default)
            => owner.Checked(View.Contains(key, cancellationToken));

        public ValueTask<IReadOnlyList<ResidentRecord>> ReadManyAsync(
            IReadOnlyList<string> keys, CancellationToken cancellationToken = default)
        {
            var root = View;
            return root.References == 0 ? owner.Checked(root.Many(keys, cancellationToken))
                : FinishAsync(Physical.ManyAsync(root, keys, cancellationToken));
        }

        public bool FitsReadWindow(ReadOnlySpan<string> keys, int byteBudget, CancellationToken token)
            => View.Fits(keys, byteBudget, token);

        public ValueTask<IReadOnlyList<ResidentRecord>?> TryReadCompleteWindowAsync(
            ReadOnlyMemory<string> keys, int byteBudget, CancellationToken cancellationToken)
            => owner.Checked(View.Complete(keys.Span, byteBudget, cancellationToken));

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _root, null) is null) return;
            Interlocked.Decrement(ref owner._pins);
            Interlocked.Exchange(ref _physical, null)?.Release();
        }
    }

    public async IAsyncEnumerable<ResidentRecord> StreamAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var batch in StreamBatchesAsync(cancellationToken).ConfigureAwait(false))
            foreach (var record in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfUnavailable();
                yield return record;
            }
    }

    public async IAsyncEnumerable<IReadOnlyList<ResidentRecord>> StreamBatchesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyList<ResidentRecord>>>? readWindow = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var snapshot = Pin();
        var window = new List<string>(_limits.ScanBatchRecords);
        var bytes = 0;
        foreach (var (key, value) in snapshot.View.Records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (window.Count >= _limits.ScanBatchRecords || value.WindowBytes > _limits.MaximumBatchBytes - bytes)
            {
                yield return await ReadAsync(window).ConfigureAwait(false);
                window = new(_limits.ScanBatchRecords);
                bytes = 0;
            }
            window.Add(key);
            bytes += value.WindowBytes;
        }
        if (window.Count != 0) yield return await ReadAsync(window).ConfigureAwait(false);

        async ValueTask<IReadOnlyList<ResidentRecord>> ReadAsync(IReadOnlyList<string> keys)
        {
            snapshot.ThrowIfUnavailable();
            var result = readWindow is null
                ? await snapshot.ReadManyAsync(keys, cancellationToken).ConfigureAwait(false)
                : await readWindow(keys, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            snapshot.ThrowIfUnavailable();
            return result;
        }
    }
}
