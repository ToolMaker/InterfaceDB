// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;
using InterfaceDB.Repositories.Adapters.Embedded;

namespace InterfaceDB.Engine.Storage.SegmentCore;

public sealed partial class SegmentCoreStore
{
    // Only the exclusive journal session can pin a view. Its only mutations
    // are transactions and it cannot compact away referenced log segments.
    internal IJournalReadSnapshot<SegmentCoreRecord> OpenJournalSnapshot(ISegmentWindowReader? reader)
    {
        using var read = new JournalIndexRead(this);
        return new JournalSnapshot(this, _primaryIndex.PinJournalVersion(), reader);
    }

    private bool Locate(string key, JournalVersions<StripedObjectLogRecordAddress>.Lease? view,
        out StripedObjectLogRecordAddress address)
        => view is null ? _primaryIndex.TryGetValue(key, out address) : view.TryGetValue(_primaryIndex, key, out address);

    // Metadata-only operations must also finish before disposal closes a paged
    // index. An idle view holds neither a file operation nor a disposal barrier.
    private readonly ref struct JournalIndexRead
    {
        private readonly SegmentCoreStore _owner;
        internal JournalIndexRead(SegmentCoreStore owner)
        {
            _owner = owner;
            Interlocked.Increment(ref owner._activeReads);
            var entered = false;
            try
            {
                owner.ThrowIfUnavailable();
                owner._indexVisibility.EnterReadLock();
                entered = true;
                // A failed publication may have faulted the store while we waited.
                owner.ThrowIfUnavailable();
            }
            catch
            {
                if (entered) owner._indexVisibility.ExitReadLock();
                Interlocked.Decrement(ref owner._activeReads);
                throw;
            }
        }

        public void Dispose()
        {
            _owner._indexVisibility.ExitReadLock();
            Interlocked.Decrement(ref _owner._activeReads);
        }
    }

    private sealed class JournalSnapshot(SegmentCoreStore store,
        JournalVersions<StripedObjectLogRecordAddress>.Lease view, ISegmentWindowReader? windowReader)
        : IJournalReadSnapshot<SegmentCoreRecord>, IVerifiedJournalReader, IOrderedJournalWindow<SegmentCoreRecord>
    {
        public void ThrowIfUnavailable()
        {
            view.ThrowIfDisposed();
            store.ThrowIfUnavailable();
        }

        public IReadOnlyList<string> GetKeysSnapshot()
        {
            using var read = new JournalIndexRead(store);
            return view.GetKeysSnapshot(store._primaryIndex);
        }

        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
            => ReadVerifiedAsync(key, null, cancellationToken);

        public async ValueTask<byte[]?> ReadVerifiedAsync(string key, byte[]? candidate, CancellationToken token)
        {
            ThrowIfUnavailable();
            token.ThrowIfCancellationRequested();
            var value = await store.ReadVerifiedAsync(key, candidate, token, view).ConfigureAwait(false);
            store.ThrowIfUnavailable();
            return value;
        }

        public ValueTask<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            cancellationToken.ThrowIfCancellationRequested();
            using var read = new JournalIndexRead(store);
            return ValueTask.FromResult(view.TryGetValue(store._primaryIndex, key, out _));
        }

        public async ValueTask<IReadOnlyList<SegmentCoreRecord>> ReadManyAsync(
            IReadOnlyList<string> keys, CancellationToken cancellationToken)
        {
            ThrowIfUnavailable();
            cancellationToken.ThrowIfCancellationRequested();
            var records = await store.ReadManyAsync(keys, cancellationToken, windowReader, view).ConfigureAwait(false);
            store.ThrowIfUnavailable();
            return records;
        }

        public async ValueTask<IReadOnlyList<SegmentCoreRecord>?> TryReadCompleteWindowAsync(
            ReadOnlyMemory<string> keys, int byteBudget, CancellationToken cancellationToken)
        {
            ThrowIfUnavailable();
            cancellationToken.ThrowIfCancellationRequested();
            if (keys.Length > 4096 || byteBudget < 0) return null;
            await store.EnterReadOperationAsync(cancellationToken).ConfigureAwait(false);
            PhysicalRead[]? selected = null;
            int[]? order = null;
            DatabaseTelemetryScope timing = default;
            try
            {
                selected = ArrayPool<PhysicalRead>.Shared.Rent(keys.Length);
                order = ArrayPool<int>.Shared.Rent(keys.Length);
                store._indexVisibility.EnterReadLock();
                try
                {
                    ThrowIfUnavailable();
                    // Paged checkpoints already group large probes by page.
                    if (store._primaryIndex.IsPaged && PrimaryIndexMap.IsBatchSize(keys.Length)) return null;
                    for (int i = 0; i < keys.Length; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var key = keys.Span[i];
                        ArgumentException.ThrowIfNullOrWhiteSpace(key);
                        if (!store.Locate(key, view, out var locator)
                            || !ChargeFrame(locator.Address.FrameLength, ref byteBudget)) return null;
                        selected[i] = new(key, locator);
                        order[i] = i;
                    }
                }
                finally { store._indexVisibility.ExitReadLock(); }

                timing = DatabaseTelemetryScope.Start(store._options.Telemetry,
                    DatabaseComponent.SegmentCore, DatabaseOperation.Read, log: true);
                var records = await store._reader.ReadOwnedAsync(selected, keys.Length, cancellationToken,
                    windowReader, order).ConfigureAwait(false);
                store.ThrowIfUnavailable();
                timing.Complete();
                return records;
            }
            catch (Exception error) { timing.Fail(error); throw; }
            finally
            {
                if (selected is not null) ArrayPool<PhysicalRead>.Shared.Return(selected, clearArray: true);
                if (order is not null) ArrayPool<int>.Shared.Return(order);
                Interlocked.Decrement(ref store._activeReads);
            }
        }

        public bool FitsReadWindow(ReadOnlySpan<string> keys, int byteBudget, CancellationToken token)
        {
            ThrowIfUnavailable();
            return store.FitsReadWindow(keys, byteBudget, token, view);
        }

        public void Dispose() => view.Dispose();
    }
}
