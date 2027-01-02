// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using InterfaceDB.Engine.Diagnostics;
using System.Text;
using InterfaceDB.Engine.Storage.Atlas.Internal;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Repositories.Adapters.Embedded;

namespace InterfaceDB.Engine.Storage.Atlas;

public sealed partial class AtlasCoreStore
{
    // Keep the existing size directory. Physical addresses are retained only when
    // a write changes a key that an active generation can see.
    private readonly record struct JournalLocation(int Group, AtlasGroupAddress Address, int Length);
    private JournalReadIndex<AtlasCoreRecord, JournalLocation>? _journalIndex;

    internal async ValueTask<IJournalReadIndex<AtlasCoreRecord>> OpenJournalIndexAsync(
        ISegmentWindowReader? windowReader, CancellationToken token)
    {
        await EnterReadOperationAsync(token).ConfigureAwait(false);
        try
        {
            // Resolve ownership once. Old groups can still contain superseded copies after a split.
            var records = await ResolveLiveRecordsAsync(token).ConfigureAwait(false);
            var sizes = new Dictionary<string, int>(records.Length, StringComparer.Ordinal);
            foreach (var record in records)
            {
                token.ThrowIfCancellationRequested();
                // Addresses include alignment padding. Keep it as a conservative upper bound
                // instead of reading every payload header during startup.
                int length = checked(record.Address.FrameLength - AtlasGroupLogFormat.FrameHeaderBytes
                    - AtlasGroupLogFormat.FrameFooterBytes - Encoding.UTF8.GetByteCount(record.Key));
                if (length < 0) throw new InvalidDataException("Invalid Atlas record length.");
                sizes.Add(record.Key, length);
            }
            return _journalIndex = new(new Lock(), sizes, LocateJournalRecord, static location => location.Length,
                (index, view) => new JournalReader(this, index, view, windowReader));
        }
        finally { ExitReadOperation(); }
    }

    // The initial inventory opens every owner. A new owner (including a split
    // child) is opened before its keys become visible. Never wait for group I/O
    // under the publication lock, or silently substitute a superseded parent.
    private JournalLocation LocateJournalRecord(string key, int length)
    {
        var route = _placement.Route(key);
        foreach (var groupId in route.ReadGroups)
        {
            if (Volatile.Read(ref _groups[groupId]) is not { IsCompletedSuccessfully: true } owner)
                throw new InvalidDataException("Published Atlas journal owner is unavailable.");
            if (!owner.Result.TryGetAddress(key, out var address)) continue;
            if (address.Kind == AtlasGroupRecordKind.Delete) break;
            return new(groupId, address, length);
        }
        throw new InvalidDataException("A live Atlas journal key has no physical address.");
    }

    private sealed class JournalReader(AtlasCoreStore store, JournalReadIndex<AtlasCoreRecord, JournalLocation> index,
        JournalVersions<JournalLocation>.Lease view,
        ISegmentWindowReader? windowReader)
        : IJournalSnapshotPayloads<AtlasCoreRecord>, IOrderedJournalWindow<AtlasCoreRecord>
    {
        public ValueTask<byte[]?> ReadAsync(string key, byte[]? candidate, CancellationToken token)
            => store.ReadVerifiedAsync(key, candidate, token, this);

        internal async ValueTask<byte[]?> ReadAtAsync(string key, byte[]? candidate, CancellationToken token)
        {
            JournalLocation location;
            lock (index.Sync)
            {
                if (index.Locate(view, key) is not { } found) return null;
                location = found;
            }
            var group = await store.GetGroupAsync(location.Group).ConfigureAwait(false);
            var result = await group.ReadAtAsync(key, location.Address, token, new(candidate)).ConfigureAwait(false);
            return result.Payload ?? throw new InvalidDataException("Atlas journal address did not resolve to a payload.");
        }

        public ValueTask<IReadOnlyList<AtlasCoreRecord>> ReadManyAsync(
            IReadOnlyList<string> keys, CancellationToken cancellationToken)
            => store.ReadManyAsync(keys, cancellationToken, windowReader, this);

        public async ValueTask<IReadOnlyList<AtlasCoreRecord>?> TryReadCompleteWindowAsync(
            ReadOnlyMemory<string> keys, int byteBudget, CancellationToken cancellationToken)
        {
            await store.EnterReadOperationAsync(cancellationToken).ConfigureAwait(false);
            AtlasPhysicalRead[]? reads = null;
            DatabaseTelemetryScope timing = default;
            try
            {
                reads = ArrayPool<AtlasPhysicalRead>.Shared.Rent(keys.Length);
                lock (index.Sync)
                {
                    long remaining = byteBudget;
                    for (int i = 0; i < keys.Length; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var key = keys.Span[i];
                        ArgumentException.ThrowIfNullOrWhiteSpace(key);
                        if (index.Locate(view, key) is not { } location) return null;
                        remaining -= JournalReadIndex<AtlasCoreRecord, JournalLocation>.WindowBytes(key, location.Length);
                        if (remaining < 0) return null;
                        reads[i] = new(i, location.Group, key, location.Address);
                    }
                }

                // Atlas already scatters sorted physical reads back to OutputIndex.
                timing = DatabaseTelemetryScope.Start(store._options.Telemetry,
                    DatabaseComponent.Atlas, DatabaseOperation.Read, log: true);
                var records = await store.ReadPhysicalAsync(reads, keys.Length, cancellationToken, windowReader)
                    .ConfigureAwait(false);
                timing.Complete();
                return records;
            }
            catch (Exception error) { timing.Fail(error); throw; }
            finally
            {
                if (reads is not null) ArrayPool<AtlasPhysicalRead>.Shared.Return(reads, clearArray: true);
                store.ExitReadOperation();
            }
        }

        internal int Resolve(IReadOnlyList<string> keys, AtlasPhysicalRead[] reads, CancellationToken token)
        {
            int count = 0;
            lock (index.Sync)
            {
                foreach (var key in keys)
                {
                    token.ThrowIfCancellationRequested();
                    ArgumentException.ThrowIfNullOrWhiteSpace(key);
                    if (index.Locate(view, key) is not { } location) continue;
                    reads[count] = new(count, location.Group, key, location.Address);
                    count++;
                }
            }
            return count;
        }
    }
}
