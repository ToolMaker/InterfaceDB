// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Diagnostics.Tracing;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Development.Benchmarks.Transactions.ProductionGate;

public static partial class TypedTcpComparison
{
    // Keep provider selection in the harness composition root. The workload uses
    // the same encoded store interface, credentials, partition limits and client.
    public sealed record StoreProfile(string Engine, string Protocol,
        Func<string, TransportLimits, int, IDatabaseTelemetry?, ValueTask<IEncodedEnvelopeStore>> Open)
    {
        internal static StoreProfile Select(string? name, IReadOnlyDictionary<string, StoreProfile>? additional)
            => name?.ToLowerInvariant() switch
        {
            null or "segmentcore" => Segment(SegmentCoreTransactionProtocol.ParticipantCommit),
            "segmentcore-wal" => Segment(SegmentCoreTransactionProtocol.MutationWriteAheadLog),
            "atlas" => Atlas(AtlasCoreTransactionProtocol.ParticipantCommitJournal),
            "atlas-wal" => Atlas(AtlasCoreTransactionProtocol.MutationWriteAheadLog),
            { } key when additional is not null && additional.TryGetValue(key, out var profile) => profile,
            _ => throw new ArgumentException("Select a registered TCP store. Built-in options are segmentcore, segmentcore-wal, atlas and atlas-wal.")
        };

        private static StoreProfile Segment(SegmentCoreTransactionProtocol protocol)
            => new("SegmentCore", protocol.ToString(), async (path, limits, capacity, source) =>
                await SegmentCoreEncodedEnvelopeStore.OpenAsync(path, limits, maximumPartitionKeys: capacity,
                    telemetry: source, transactionProtocol: protocol, keyIndexFactory: Index(capacity)));

        private static StoreProfile Atlas(AtlasCoreTransactionProtocol protocol)
            => new("Atlas", protocol.ToString(), async (path, limits, capacity, source) =>
                await JournaledEncodedEnvelopeStore<AtlasCoreRecord, AtlasCoreCheckpointResult>.OpenAsync(
                    new AtlasCoreJournalFactory(), path, new AtlasCoreOptions
                    {
                        TransactionProtocol = protocol, Telemetry = source
                    }, limits, maximumPartitionKeys: capacity, keyIndexFactory: Index(capacity)));

        public static IPartitionKeyIndexFactory Index(int capacity)
            => new BoundedPartitionKeyIndexFactory(new() { MaximumKeys = capacity });
    }

    private sealed record BatchProfile(string Name, bool Pipeline, bool StableProtobuf)
    {
        public static BatchProfile? Parse(string? name) => name?.ToLowerInvariant() switch
        {
            null => null,
            "separate" => new("separate", false, true),
            "grouped" => new("grouped", true, true),
            "serializer-default" => new("serializer-default", true, false),
            _ => throw new ArgumentException("Use --batch-profile=separate|grouped|serializer-default.")
        };
    }

    private sealed record BatchObservation(int Rows, int DependentReplies, int GroupedControlWrites,
        int CommitReplies, double? Milliseconds);

    // Only enabled for the sequential, dedicated insert phase. No user data, keys
    // or connection identifiers are collected. Observe actual frames even when a
    // serializer or negotiated capability makes the requested path ineligible.
    private sealed class BatchObserver : EventListener
    {
        private int _dependent, _groups, _commits;
        private long _start;

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "InterfaceDB-Transport-Phases") EnableEvents(source, EventLevel.Verbose);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.Payload is not { Count: >= 2 } data) return;
            if (e.EventName == "ReplyWait")
            {
                if (data[1] is 1L) Interlocked.Increment(ref _dependent);
                if (data[0] is (long)EncodedStoreCommand.ApplyBatch) Interlocked.Increment(ref _commits);
            }
            // Transport v4 request kind 3. Only the client writes the three
            // controls together. Never count a coalesced set of host replies.
            if (e.EventName == "FrameWrite" && data[0] is 3L && data[1] is 3L)
                Interlocked.Increment(ref _groups);
        }

        public void Begin(bool verifyOnly)
        {
            _dependent = _groups = _commits = 0;
            _start = verifyOnly ? 0 : Stopwatch.GetTimestamp();
        }

        public BatchObservation Complete(int rows)
        {
            double? elapsed = _start == 0 ? null : Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
            if (_commits != 1 || _dependent <= 0 || _groups > 1)
                throw new InvalidDataException("Missing or ambiguous SaveMany transport observations.");
            return new(rows, _dependent, _groups, _commits, elapsed);
        }
    }
}
