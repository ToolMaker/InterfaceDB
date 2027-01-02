// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.Binary;

namespace InterfaceDB.Networking.Tcp.Search;

internal sealed partial class SearchPartition<T>
{
    private readonly Lock? _snapshotGate;
    private TcpSearchIndexCheckpoints.Binding? _binding;
    private string? _checkpointCursor;
    private bool _restored, _idle;
    private volatile bool _dirty;
    private const int FormatVersion = 1;

    private void ClearIndex()
    {
        _candidates = null;
        _directory.Clear();
        _index.Clear();
        _nullTextCounts.Clear();
        _largestPayload = 0;
    }

    // Only idle partitions may be frozen. A request for this scope can wait for a
    // bounded copy of row handles, never for serialization, encryption or disk I/O.
    internal bool SetIdle(bool idle)
    {
        lock (_snapshotGate!)
        {
            _idle = idle;
            return _dirty;
        }
    }

    internal async ValueTask PrepareAsync(TcpSearchIndexCheckpoints checkpoints, string scope,
        TransportLimits limits, bool restore, CancellationToken token)
    {
        if (_binding?.Limits == limits) return;
        var binding = checkpoints.Bind(scope, _index.SchemaFingerprint, limits);
        _binding = binding;
        ClearIndex();
        _checkpointCursor = null;
        _dirty = _restored = false;
        if (!restore || !checkpoints.RestoreOnStartup) return;
        try
        {
            var decoded = await checkpoints.ReadAsync(binding, token).ConfigureAwait(false);
            if (decoded is null)
            {
                checkpoints.Settings.Report(TcpSearchIndexCheckpointEvent.Miss);
                return;
            }
            try
            {
                Restore(decoded.Plaintext, limits, token);
                _dirty = decoded.RequiresReencryption;
                _restored = true;
            }
            finally { CryptographicOperations.ZeroMemory(decoded.Plaintext); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Only the derived read is optional. Authorization, journal checks and
            // authoritative record reads happen outside this fallback boundary.
            ClearIndex();
            _checkpointCursor = null;
            checkpoints.Settings.Report(TcpSearchIndexCheckpointEvent.ReadFailed);
        }
    }

    private void Restore(byte[] plaintext, TransportLimits limits, CancellationToken token)
    {
        _checkpointCursor = SerializerRegistration.Sequences.Read<CheckpointDecoder, string>(plaintext,
            new(this, plaintext.Length, limits, token));
    }

    private readonly struct CheckpointDecoder(SearchPartition<T> owner, int length, TransportLimits limits,
        CancellationToken token) : ISequenceDecoder<string>
    {
        public string Decode<TReader>(ref TReader reader) where TReader : ISequenceReader, allows ref struct
            => owner.ReadCheckpoint(ref reader, length, limits, token);
    }

    private string ReadCheckpoint<TReader>(ref TReader reader, int length, TransportLimits limits, CancellationToken token)
        where TReader : ISequenceReader, allows ref struct
    {
        if (reader.ReadInt32() != FormatVersion) throw new InvalidDataException("Unknown search checkpoint format.");
        var cursor = reader.ReadString();
        var count = reader.ReadInt32();
        if (string.IsNullOrWhiteSpace(cursor) || TcpSearchProtocol.Utf8.GetByteCount(cursor) > limits.MaximumKeyBytes
            || count < 0 || count > _options.MaximumRecords || count > (length - reader.Consumed) / (4L + _definitions.Length))
            throw new InvalidDataException("Invalid search checkpoint header.");

        using var bulk = _index.BeginBulkLoad();
        for (var i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var key = reader.ReadString();
            var size = reader.ReadInt32();
            var revision = reader.ReadInt64();
            if (string.IsNullOrWhiteSpace(key) || size <= 0 || size > limits.MaximumPayloadBytes || size > _options.MaximumBytes - _directory.Bytes
                || revision <= 0 || key == RepositoryRevisionStore.ClockKey
                || TcpSearchProtocol.Utf8.GetByteCount(key) > limits.MaximumKeyBytes)
                throw new InvalidDataException("Invalid search checkpoint entry.");
            _directory.Add(key, size, revision);
            _largestPayload = Math.Max(_largestPayload, size);
            AddScalars(key, TcpCheckpointScalars.Read(ref reader, _index.ValueTypes));
        }
        if (!reader.End) throw new InvalidDataException("Trailing data in search checkpoint.");
        _directory.Complete(cursor, limits);
        return cursor;
    }

    internal async ValueTask<bool> SaveIfIdleAsync(TcpSearchIndexCheckpoints checkpoints)
    {
        KeyValuePair<string, SearchScalarRow>[] rows;
        RepositoryKeyDirectory.Entry[] entries;
        TcpSearchIndexCheckpoints.Binding binding;
        string cursor;
        var maximumBytes = checkpoints.Settings.MaximumCheckpointBytes;
        lock (_snapshotGate!)
        {
            if (!_idle || !_dirty || _binding is null || _checkpointCursor is null) return false;
            if (_directory.Count * (4L + _definitions.Length) > maximumBytes)
                throw new InvalidDataException("Search index exceeds the checkpoint bound.");
            binding = _binding;
            cursor = _checkpointCursor;
            rows = _index.CaptureScalarRows();
            if (_directory.Count != rows.Length) throw new InvalidDataException("Incomplete search index.");
            entries = new RepositoryKeyDirectory.Entry[rows.Length];
            for (int i = 0; i < rows.Length; i++)
                if (!_directory.TryGet(rows[i].Key, out entries[i]))
                    throw new InvalidDataException("Search index has no corresponding directory entry.");
            _dirty = false;
        }

        try
        {
            using var buffer = new CheckpointBuffer(maximumBytes);
            SerializerRegistration.Sequences.Write(buffer, new CheckpointEncoder(cursor, rows, entries));
            await checkpoints.WriteAsync(binding, buffer.Written).ConfigureAwait(false);
            checkpoints.Settings.Report(TcpSearchIndexCheckpointEvent.Saved);
            return true;
        }
        catch
        {
            lock (_snapshotGate!) _dirty = true;
            throw;
        }
    }

    private readonly struct CheckpointEncoder(string cursor, KeyValuePair<string, SearchScalarRow>[] rows,
        RepositoryKeyDirectory.Entry[] entries) : ISequenceEncoder
    {
        public void Encode<TWriter>(ref TWriter writer) where TWriter : ISequenceWriter, allows ref struct
        {
            writer.Write(FormatVersion);
            TcpCheckpointScalars.WriteText(ref writer, cursor);
            writer.Write(rows.Length);
            for (var i = 0; i < rows.Length; i++)
            {
                TcpCheckpointScalars.WriteText(ref writer, rows[i].Key);
                writer.Write(entries[i].Bytes);
                writer.Write(entries[i].Revision);
                TcpCheckpointScalars.Write(ref writer, rows[i].Value.Values);
            }
        }
    }
}
