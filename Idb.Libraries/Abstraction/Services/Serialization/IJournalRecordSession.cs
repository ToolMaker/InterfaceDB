// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Transactions;

namespace InterfaceDB.Engine.Storage.Records;

// Optional for journal sessions only. The producer and batch may both keep the
// freshly encoded, non-pooled snapshot. Neither may ever mutate or recycle it,
// even after commit, cancellation or failure. Other payloads still use SaveAsync.
internal interface IImmutableJournalBatch : IAtomicRecordBatch
{
    ValueTask SaveJournalAsync(string key, byte[] snapshot, CancellationToken token);
}

// The candidate must remain immutable. Implementations must read and validate
// the durable value and return the candidate only on an exact byte match.
internal interface IVerifiedJournalReader : IRecordReader
{
    ValueTask<byte[]?> ReadVerifiedAsync(string key, byte[] candidate, CancellationToken token);
}

// Optional for immutable, previously validated stable segments only. A provider
// may return the same proof only while the key in this exact read view still
// resolves to the original record and every verified backing page is resident.
// Without that guarantee perform a normal verified read. Candidates and proofs
// stay private to the journal cache and must never be modified or recycled.
internal interface IResidentJournalReader : IVerifiedJournalReader
{
    // A cheap upper bound lets disabled or small caches use the ordinary path.
    int MaximumResidentBytes { get; }
    ValueTask<(byte[]? Bytes, object? Proof)> ReadResidentAsync(
        string key, byte[] candidate, object? proof, CancellationToken token);
}

/// <summary>An exclusive session whose native batch durably commits all records together.
/// The bounds describe the current live keys, including internal records, without reading values.
/// An owned batch never modifies or recycles its buffers, even after disposal.</summary>
internal interface IJournalRecordSession<TRecord, TCheckpoint> :
    IRecordSession<TRecord>, ICheckpointStore<TCheckpoint>, IVerifiedJournalReader
{
    ValueTask<IJournalReadIndex<TRecord>> OpenJournalIndexAsync(CancellationToken token);
    (string Key, byte[] Payload) Unpack(TRecord record);
    bool IsCapacityRejection(Exception error, bool staging);
}

// Only a dedicated journal session creates this index. Bounds and physical
// addresses are published together, after the provider's durable commit.
internal interface IJournalReadIndex<TRecord>
{
    int Count { get; }
    IReadOnlyList<string> GetKeysSnapshot();
    bool FitsReadWindow(ReadOnlySpan<string> keys, int byteBudget, CancellationToken token);
    IJournalReadSnapshot<TRecord> OpenReadSnapshot(Action requireAvailable);
}

// Implementations use the provider's original physical readers, verification
// and I/O limits. The index supplies existence, size and key metadata.
internal interface IJournalSnapshotPayloads<TRecord> : IBatchRecordReader<TRecord>
{
    ValueTask<byte[]?> ReadAsync(string key, byte[]? candidate, CancellationToken token);
}
