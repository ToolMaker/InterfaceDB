// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text;
using InterfaceDB.Engine.Storage.Records;

namespace InterfaceDB.Repositories.Adapters.Embedded;

/// <summary>
/// The journal's existing size directory also supplies the metadata for a pinned read.
/// The engine holds Sync while publishing a batch, never while flushing it. A payload
/// reader captures an immutable root or resolves retained addresses under the same lock.
/// </summary>
internal sealed class JournalReadIndex<TRecord, TLocation>(
    Lock sync, Dictionary<string, int> sizes, Func<string, int, TLocation> locate, Func<TLocation, int> payloadBytes,
    Func<JournalReadIndex<TRecord, TLocation>, JournalVersions<TLocation>.Lease, IJournalSnapshotPayloads<TRecord>> capture)
    : IJournalReadIndex<TRecord>, IJournalPayloadLengths where TLocation : struct
{
    private readonly JournalVersions<TLocation> _versions = new();
    internal Lock Sync => sync;
    private IReadOnlyDictionary<string, int> Sizes => sizes;

    bool IJournalPayloadLengths.TryGetPayloadLength(string key, out int bytes)
    {
        lock (sync) return sizes.TryGetValue(key, out bytes);
    }

    // Called just before replacing the provider's live address. Keep the original
    // slot only for active readers. Unchanged addresses stay in the engine's index.
    internal void Publish(string key, int? length)
    {
        if (_versions.HasReaders)
            _versions.Preserve(key, sizes.TryGetValue(key, out var old) ? locate(key, old) : null);
        if (length.HasValue) sizes[key] = length.Value;
        else sizes.Remove(key);
    }

    internal TLocation? Locate(JournalVersions<TLocation>.Lease view, string key)
    {
        if (view.TryGetOriginal(key, out var original)) return original;
        return sizes.TryGetValue(key, out var size) ? locate(key, size) : null;
    }

    private bool TryGetSize(JournalVersions<TLocation>.Lease? view, string key, out int size)
    {
        if (view is null || !view.TryGetOriginal(key, out var original)) return sizes.TryGetValue(key, out size);
        size = original.HasValue ? payloadBytes(original.Value) : 0;
        return original.HasValue;
    }

    public int Count { get { lock (sync) return sizes.Count; } }

    public IReadOnlyList<string> GetKeysSnapshot()
    {
        lock (sync) return sizes.Keys.ToArray();
    }

    public bool FitsReadWindow(ReadOnlySpan<string> keys, int byteBudget, CancellationToken token)
        => Fits(keys, byteBudget, token, null);

    internal static long WindowBytes(string key, int size) => 8L + Encoding.UTF8.GetByteCount(key) + size;

    internal bool Fits(ReadOnlySpan<string> keys, int byteBudget, CancellationToken token,
        JournalVersions<TLocation>.Lease? view, bool requireAll = false)
    {
        token.ThrowIfCancellationRequested();
        long remaining = byteBudget;
        lock (sync)
        {
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested();
                if (TryGetSize(view, key, out var size))
                {
                    remaining -= WindowBytes(key, size);
                    if (remaining < 0) return false;
                }
                else if (requireAll) return false;
            }
        }
        return remaining >= 0;
    }

    public IJournalReadSnapshot<TRecord> OpenReadSnapshot(Action requireAvailable)
    {
        lock (sync)
        {
            requireAvailable();
            var view = _versions.Pin();
            try { return new Snapshot(this, view, capture(this, view), requireAvailable); }
            catch { view.Dispose(); throw; }
        }
    }

    private sealed class Snapshot(JournalReadIndex<TRecord, TLocation> index, JournalVersions<TLocation>.Lease view,
        IJournalSnapshotPayloads<TRecord> reader, Action requireAvailable)
        : IJournalReadSnapshot<TRecord>, IVerifiedJournalReader, IOrderedJournalWindow<TRecord>
    {
        // A disposed snapshot can outlive its consumer. Release the payload reader
        // as well as its version lease so an old immutable root can be collected.
        private IJournalSnapshotPayloads<TRecord>? _reader = reader;
        private IJournalSnapshotPayloads<TRecord> Reader =>
            Volatile.Read(ref _reader) ?? throw new ObjectDisposedException(nameof(Snapshot));

        public void ThrowIfUnavailable()
        {
            view.ThrowIfDisposed();
            requireAvailable();
        }

        public IReadOnlyList<string> GetKeysSnapshot()
        {
            lock (index.Sync)
            {
                ThrowIfUnavailable();
                return view.GetKeysSnapshot(index.Sizes);
            }
        }

        public bool FitsReadWindow(ReadOnlySpan<string> keys, int byteBudget, CancellationToken token)
        {
            ThrowIfUnavailable();
            var fits = index.Fits(keys, byteBudget, token, view);
            requireAvailable();
            return fits;
        }

        public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            cancellationToken.ThrowIfCancellationRequested();
            lock (index.Sync)
            {
                ThrowIfUnavailable();
                return ValueTask.FromResult(index.TryGetSize(view, key, out _));
            }
        }

        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
            => ReadVerifiedAsync(key, null, cancellationToken);

        public async ValueTask<byte[]?> ReadVerifiedAsync(string key, byte[]? candidate, CancellationToken token)
        {
            ThrowIfUnavailable();
            token.ThrowIfCancellationRequested();
            var result = await Reader.ReadAsync(key, candidate, token).ConfigureAwait(false);
            requireAvailable();
            return result;
        }

        public async ValueTask<IReadOnlyList<TRecord>?> TryReadCompleteWindowAsync(
            ReadOnlyMemory<string> keys, int byteBudget, CancellationToken cancellationToken)
        {
            ThrowIfUnavailable();
            cancellationToken.ThrowIfCancellationRequested();
            if (keys.Length > 4096 || byteBudget < 0 || Reader is not IOrderedJournalWindow<TRecord> ordered)
                return null;
            var records = await ordered.TryReadCompleteWindowAsync(keys, byteBudget, cancellationToken).ConfigureAwait(false);
            requireAvailable();
            return records;
        }

        public async ValueTask<IReadOnlyList<TRecord>> ReadManyAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
        {
            ThrowIfUnavailable();
            cancellationToken.ThrowIfCancellationRequested();
            var result = await Reader.ReadManyAsync(keys, cancellationToken).ConfigureAwait(false);
            requireAvailable();
            return result;
        }

        public void Dispose()
        {
            view.Dispose();
            Volatile.Write(ref _reader, null);
        }
    }
}
