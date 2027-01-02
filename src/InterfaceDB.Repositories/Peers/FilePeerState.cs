// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Repositories.Peers;

/// <summary>Optional metadata protection. Use a strict context-bound encryptor and a separate directory per scope.</summary>
public sealed record PeerFileOptions
{
    public IContextualEncryptor? MetadataEncryptor { get; init; }
    public IFilePublication? Publication { get; init; }
}

internal sealed class PeerStateDirectory(string path, PeerFileOptions? options = null) : IAsyncDisposable
{
    private readonly string _root = Path.GetFullPath(path);
    private FileStream? _owner;
    private string? _scope;
    private readonly IContextualEncryptor? _encryptor = options?.MetadataEncryptor;
    private readonly IFilePublication _publication =
        options?.Publication ?? InterfaceDB.Engine.Storage.Files.PlatformFilePublication.Instance;
    public async ValueTask InitializeAsync(string scope, CancellationToken token)
        => _ = await OpenAsync(scope, null, null, token).ConfigureAwait(false);

    // Resolve the stored layout while holding the directory lease. Even a ledger
    // with no assignments has a binding, so file presence alone is insufficient.
    internal ValueTask<bool> OpenLedgerAsync(string scope, bool? requested, CancellationToken token)
        => OpenAsync(scope, "blocks-v1\0" + scope, requested, token);

    private byte[] Binding(string scope) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(_encryptor is null ? scope : "encrypted-peer-v1\0" + scope));

    private async ValueTask<bool> OpenAsync(string scope, string? blocks, bool? requested, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_owner is not null)
        {
            if (scope != _scope && (blocks is null || blocks != _scope)) throw new InvalidDataException("Peer state belongs to another scope.");
            return blocks is not null && blocks == _scope;
        }
        _publication.EnsureDirectory(_root);
        var owner = new FileStream(Path.Combine(_root, ".owner"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var binding = Path.Combine(_root, ".scope");
            var useBlocks = blocks is not null && requested != false;
            if (File.Exists(binding))
            {
                if (new FileInfo(binding).Length != SHA256.HashSizeInBytes)
                    throw new InvalidDataException("Invalid peer state binding.");
                var saved = await File.ReadAllBytesAsync(binding, token).ConfigureAwait(false);
                useBlocks = blocks is not null && CryptographicOperations.FixedTimeEquals(saved, Binding(blocks));
                if ((!useBlocks && !CryptographicOperations.FixedTimeEquals(saved, Binding(scope)))
                    || (requested.HasValue && requested.Value != useBlocks))
                    throw new InvalidDataException("Peer state belongs to another endpoint, account, contract or ledger layout.");
            }
            else
            {
                if (blocks is not null && (File.Exists(Path.Combine(_root, "allocations.json")) || Files("*.allocations").Any()))
                    throw new InvalidDataException("Missing sequence ledger binding.");
                await WriteBytesAsync(".scope", Binding(useBlocks ? blocks! : scope), token).ConfigureAwait(false);
            }
            if (blocks is not null && (useBlocks ? File.Exists(Path.Combine(_root, "allocations.json")) : Files("*.allocations").Any()))
                throw new InvalidDataException("Mixed sequence ledger layouts.");
            _scope = useBlocks ? blocks : scope;
            _owner = owner;
            return useBlocks;
        }
        catch { owner.Dispose(); throw; }
    }
    public IEnumerable<string> Files(string pattern) => Directory.EnumerateFiles(_root, pattern).Select(Path.GetFileName)!;
    public async ValueTask<T?> ReadAsync<T>(string name, long maximum, CancellationToken token)
    {
        var path = Path.Combine(_root, name);
        if (!File.Exists(path)) return default;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (_encryptor is not null)
        {
            if (stream.Length > maximum + 65536 + 256 || stream.Length > Array.MaxLength)
                throw new InvalidDataException("Encrypted peer state exceeds its configured size limit.");
            var cipher = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(cipher, token).ConfigureAwait(false);
            var plain = _encryptor.Decrypt(cipher, Context(name));
            try
            {
                if (plain.LongLength > maximum) throw new InvalidDataException("Peer state exceeds its configured size limit.");
                return JsonSerializer.Deserialize<T>(plain) ?? throw new InvalidDataException("Invalid peer state.");
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        if (stream.Length > maximum) throw new InvalidDataException("Peer state exceeds its configured size limit.");
        return await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: token).ConfigureAwait(false)
            ?? throw new InvalidDataException("Invalid peer state.");
    }
    public ValueTask WriteAsync<T>(string name, T value, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (_encryptor is null) return WriteBytesAsync(name, bytes, token);
        try { return WriteBytesAsync(name, _encryptor.Encrypt(bytes, Context(name)), token); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private byte[] Context(string name) => Encoding.UTF8.GetBytes("InterfaceDB.PeerState.v1\0" + _scope + "\0" + name);
    private async ValueTask WriteBytesAsync(string name, byte[] value, CancellationToken token)
    {
        var target = Path.Combine(_root, name);
        var temporary = target + ".pending";
        await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
            16 * 1024, FileOptions.Asynchronous))
        {
            await stream.WriteAsync(value, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
            _publication.FlushFile(stream.SafeFileHandle);
        }
        _publication.Replace(temporary, target);
    }
    public ValueTask DisposeAsync() { _owner?.Dispose(); _owner = null; return ValueTask.CompletedTask; }
}

/// <summary>Local write-ahead state and reusable opaque payload snapshots. Borrowed entries must not be mutated.</summary>
public sealed class FilePeerJournal(string directory, PeerLimits? limits = null) : IPeerJournal
{
    private readonly PeerStateDirectory _directory = new(directory);
    public FilePeerJournal(string directory, PeerLimits? limits, PeerFileOptions options) : this(directory, limits)
        => _directory = new(directory, options ?? throw new ArgumentNullException(nameof(options)));

    private readonly PeerLimits _limits = limits ?? new();
    private Dictionary<string, PeerJournalEntry> _entries = new(StringComparer.Ordinal);
    private bool _initialized;
    private string? _scope;
    private long _bytes;
    public async ValueTask InitializeAsync(string scope, CancellationToken cancellationToken = default)
    {
        if (_initialized) { if (_scope != scope) throw new InvalidOperationException("A journal instance belongs to one scope."); return; }
        _limits.Validate();
        await _directory.InitializeAsync(scope, cancellationToken).ConfigureAwait(false);
        var entries = new Dictionary<string, PeerJournalEntry>(StringComparer.Ordinal);
        long bytes = 0;
        foreach (var file in _directory.Files("*.record"))
        {
            var entry = await _directory.ReadAsync<PeerJournalEntry>(file, _limits.MaximumPayloadBytes * 5L + 16_384, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException("Missing peer entry.");
            Validate(entry);
            if (Name(entry.RecordId) != file || !entries.TryAdd(entry.RecordId, entry)) throw new InvalidDataException("Invalid peer record identity.");
            bytes += Size(entry);
            if (entries.Count > _limits.MaximumRecords || bytes > _limits.MaximumReplicaBytes)
                throw new InvalidDataException("Peer journal exceeds configured capacity.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        _entries = entries;
        _bytes = bytes;
        _scope = scope; _initialized = true;
    }
    public ValueTask<IReadOnlyList<PeerJournalEntry>> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_initialized) throw new InvalidOperationException("Initialize the journal first.");
        return ValueTask.FromResult<IReadOnlyList<PeerJournalEntry>>(_entries.Values.ToArray());
    }
    public async ValueTask PutAsync(PeerJournalEntry entry, CancellationToken cancellationToken = default)
    {
        if (!_initialized) throw new InvalidOperationException("Initialize the journal first.");
        Validate(entry);
        _entries.TryGetValue(entry.RecordId, out var before);
        var bytes = _bytes - Size(before) + Size(entry);
        if (before is null && _entries.Count >= _limits.MaximumRecords || bytes > _limits.MaximumReplicaBytes)
            throw new PeerProtocolException(PeerError.LimitExceeded);
        await _directory.WriteAsync(Name(entry.RecordId), entry, cancellationToken).ConfigureAwait(false);
        _entries[entry.RecordId] = entry; _bytes = bytes;
    }
    private void Validate(PeerJournalEntry entry)
    {
        if (entry.Committed is null && entry.Pending is null && entry.Publishing is null) throw new InvalidDataException("Empty peer entry.");
        if (entry.Committed is { } committed) Check(committed, true);
        if (entry.Pending is { } pending) Check(pending, false);
        if (entry.Publishing is { } publishing) Check(publishing, false);
        void Check(PeerRecord record, bool assigned)
        {
            record.Descriptor.Validate(assigned);
            if (record.Descriptor.RecordId != entry.RecordId || !assigned && record.Descriptor.Sequence != 0
                || record.Payload.Length > _limits.MaximumPayloadBytes
                || record.Descriptor.Deleted && record.Payload.Length != 0
                || Convert.ToHexString(SHA256.HashData(record.Payload)) != record.Descriptor.PayloadHash)
                throw new InvalidDataException("Invalid peer journal payload.");
        }
    }
    private static long Size(PeerJournalEntry? entry) => (entry?.Committed?.Payload.LongLength ?? 0)
        + (entry?.Pending?.Payload.LongLength ?? 0) + (entry?.Publishing?.Payload.LongLength ?? 0);
    private static string Name(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))) + ".record";
    public ValueTask DisposeAsync() => _directory.DisposeAsync();
}

/// <summary>Single-owner relay allocation metadata. Back up this directory; losing it cannot be repaired from a counter alone.</summary>
public sealed class FilePeerSequenceLedger : IPeerSequenceLedger, IPeerHeadLookup
{
    // Only the last 32 assignments can be rewritten. Older blocks remain complete
    // deduplication history. Separate scope bindings prevent mixing
    // the single-file and incremental layouts.
    private const int BlockSize = 32;
    private readonly int _maximumOperations;
    private readonly bool? _requestedLayout;
    private bool _incremental;
    private readonly List<Allocation> _tail = new(BlockSize);

    public FilePeerSequenceLedger(string directory, int maximumOperations = 100_000)
        : this(directory, maximumOperations, new PeerFileOptions()) { }

    public FilePeerSequenceLedger(string directory, int maximumOperations, PeerFileOptions options)
    {
        _maximumOperations = maximumOperations;
        _directory = new(directory, options ?? throw new ArgumentNullException(nameof(options)));
    }

    public FilePeerSequenceLedger(string directory, int maximumOperations, PeerFileOptions options,
        bool incremental) : this(directory, maximumOperations, options)
        => _requestedLayout = incremental;

    private static string BlockName(long sequence)
        => FormattableString.Invariant($"block-{(sequence - 1) / BlockSize:D8}.allocations");

    private sealed record Allocation(PeerRecordDescriptor Record, string Principal);
    private readonly PeerStateDirectory _directory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, Allocation> _operations = [];
    private readonly Dictionary<string, PeerRecordDescriptor> _heads = new(StringComparer.Ordinal);
    private long _sequence;
    private bool _initialized;
    private string? _scope;
    public async ValueTask InitializeAsync(string scope, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized) { if (_scope != scope) throw new InvalidOperationException("A ledger instance belongs to one dataset."); return; }
            if (_maximumOperations is < 1 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(_maximumOperations));
            _incremental = await _directory.OpenLedgerAsync(scope, _requestedLayout, cancellationToken).ConfigureAwait(false);
            _operations.Clear();
            _heads.Clear();
            _tail.Clear();
            _sequence = 0;
            if (_incremental)
            {
                var blocks = _directory.Files("*.allocations").Take((_maximumOperations - 1) / BlockSize + 2)
                    .Order(StringComparer.Ordinal).ToArray();
                for (int index = 0; index < blocks.Length; index++)
                {
                    if (blocks[index] != BlockName(_sequence + 1)) throw new InvalidDataException("Missing sequence block.");
                    var block = await _directory.ReadAsync<Allocation[]>(blocks[index], BlockSize * 16_384L, cancellationToken).ConfigureAwait(false);
                    if (block is not { Length: > 0 and <= BlockSize } || index < blocks.Length - 1 && block.Length != BlockSize
                        || _sequence + block.Length > _maximumOperations)
                        throw new InvalidDataException("Invalid sequence block.");
                    foreach (var entry in block) Restore(entry);
                    if (block.Length < BlockSize) _tail.AddRange(block);
                }
            }
            else
            {
                var saved = await _directory.ReadAsync<Allocation[]>("allocations.json", _maximumOperations * 2048L, cancellationToken).ConfigureAwait(false) ?? [];
                if (saved.Length > _maximumOperations) throw new InvalidDataException("Allocation ledger exceeds its limit.");
                foreach (var entry in saved) Restore(entry);
            }

            void Restore(Allocation allocation)
            {
                var item = allocation.Record; item.Validate(true);
                var previous = _heads.GetValueOrDefault(item.RecordId);
                if (item.Sequence != checked(_sequence + 1) || item.BaseSequence != (previous?.Sequence ?? 0)
                    || item.CreatedSequence != (previous?.CreatedSequence ?? item.Sequence)
                    || previous is not null && previous.HistoryDateUtc != item.HistoryDateUtc
                    || !_operations.TryAdd(item.MutationId, allocation)) throw new InvalidDataException("Broken sequence ledger.");
                _sequence = item.Sequence; _heads[item.RecordId] = item;
            }
            _scope = scope; _initialized = true;
        }
        finally { _gate.Release(); }
    }
    public async ValueTask<PeerRecordDescriptor> AllocateAsync(PeerRecordDescriptor mutation, string principal,
        CancellationToken cancellationToken = default)
    {
        mutation.Validate(false);
        if (mutation.Sequence != 0 || string.IsNullOrWhiteSpace(principal)) throw new PeerProtocolException(PeerError.InvalidRequest);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_initialized) throw new InvalidOperationException("Initialize the ledger first.");
            if (_operations.TryGetValue(mutation.MutationId, out var previous))
            {
                if (previous.Principal != principal || previous.Record with { Sequence = 0, CreatedSequence = 0 } != mutation)
                    throw new PeerProtocolException(PeerError.Conflict);
                return previous.Record;
            }
            var head = _heads.GetValueOrDefault(mutation.RecordId);
            if (mutation.BaseSequence != (head?.Sequence ?? 0) || head is not null && head.HistoryDateUtc != mutation.HistoryDateUtc)
                throw new PeerProtocolException(PeerError.Conflict);
            if (_operations.Count >= _maximumOperations) throw new PeerProtocolException(PeerError.LimitExceeded);
            var assigned = mutation with { Sequence = checked(_sequence + 1),
                CreatedSequence = head is null ? checked(_sequence + 1) : head.CreatedSequence };
            if (_incremental && Encoding.UTF8.GetByteCount(principal) > 1024) throw new PeerProtocolException(PeerError.LimitExceeded);
            var addition = new Allocation(assigned, principal);
            try
            {
                if (_incremental)
                {
                    // The gate owns this tail through serialization and publication.
                    // Its size is bounded by BlockSize regardless of ledger length.
                    _tail.Add(addition);
                    try { await _directory.WriteAsync(BlockName(assigned.Sequence), _tail, cancellationToken).ConfigureAwait(false); }
                    catch { _tail.RemoveAt(_tail.Count - 1); throw; }
                    if (_tail.Count == BlockSize) _tail.Clear();
                }
                else await _directory.WriteAsync("allocations.json", _operations.Values.Append(addition), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch
            {
                // A publication barrier can fail after the new file becomes visible.
                // Reload before assigning another sequence, even when retrying the same mutation.
                _initialized = false;
                throw;
            }
            _operations.Add(assigned.MutationId, addition); _heads[assigned.RecordId] = assigned; _sequence = assigned.Sequence;
            return assigned;
        }
        finally { _gate.Release(); }
    }
    async ValueTask<(PeerRecordDescriptor? Head, int Count)> IPeerHeadLookup.ReadHeadAsync(
        string recordId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_initialized) throw new InvalidOperationException("Initialize the ledger first.");
            return (_heads.GetValueOrDefault(recordId), _heads.Count);
        }
        finally { _gate.Release(); }
    }

    public async ValueTask<IReadOnlyList<PeerRecordDescriptor>> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { if (!_initialized) throw new InvalidOperationException("Initialize the ledger first."); return _heads.Values.OrderBy(r => r.Sequence).ToArray(); }
        finally { _gate.Release(); }
    }
    public async ValueTask DisposeAsync() { await _gate.WaitAsync().ConfigureAwait(false); try { await _directory.DisposeAsync().ConfigureAwait(false); } finally { _gate.Release(); } }
}
