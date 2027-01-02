// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using System.Security.Cryptography;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Transfers;

namespace InterfaceDB.Security.Encryption;

/// <summary>
/// A local witness for a separately secured, durable directory. The directory must
/// never be writable or restorable by the principals able to replace database files.
/// Requires Windows or supported Linux file handles and locking. Supply an
/// independent IRecordRollbackAnchor if the platform or trust boundary differs.
/// </summary>
public sealed class FileRecordRollbackAnchor : IRecordRollbackAnchor
{
    private static ReadOnlySpan<byte> Magic => "IDB-ANCHOR-01"u8;
    private const int DigestBytes = 32;
    private const int EntrySize = DigestBytes + 1 + DigestBytes;
    private const int MaxEntriesPerFrame = 1_000_000;
    private readonly string _path;
    private readonly string _directory;
    private readonly string _name;
    private readonly TransferIdentity _parent;
    private readonly TransferIdentity _file;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly ReaderWriterLockSlim _state = new();
    private readonly Dictionary<string, string> _heads = new(StringComparer.Ordinal);
    private byte[] _tail = [];
    private byte[] _header = [];
    private long _offset;

    private readonly IFilePublication _publication;

    private FileRecordRollbackAnchor(string path, bool create, IFilePublication publication)
    {
        _publication = publication ?? throw new ArgumentNullException(nameof(publication));
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _directory = Path.GetDirectoryName(_path) ?? throw new ArgumentException("A trusted directory is required.", nameof(path));
        _name = TransferFileSystem.Component(Path.GetFileName(_path));
        using var trusted = TransferTree.AnchorParent(_directory);
        _parent = trusted.AnchorDirectory.Identity;
        PlatformFileLeaseValidation.RequireLockingEnabled();
        trusted.RequireAnchorLocks();
        if (create)
        {
            using var file = trusted.TryOpenAnchor(_name, AnchorAccess.Create, out _file)
                ?? throw new IOException("Unable to provision the rollback anchor exclusively.");
            file.Write(Magic);
            file.Write(RandomNumberGenerator.GetBytes(DigestBytes));
            file.Flush();
            _publication.FlushFile(file.SafeFileHandle);
            _publication.FlushDirectory(trusted.AnchorDirectory.AccessPath);
            trusted.VerifyLocation();
            file.Position = 0;
            Refresh(file);
        }
        else
        {
            using var file = AcquireAsync(AnchorAccess.Verify, null, default).AsTask().GetAwaiter().GetResult();
            _file = TransferFileSystem.Current.FileIdentity(file.SafeFileHandle);
            Refresh(file);
        }
    }

    /// <summary>Provision once. Never use this to handle a failed Open.</summary>
    public static FileRecordRollbackAnchor Create(string path) => Create(path, PlatformFilePublication.Instance);
    public static FileRecordRollbackAnchor Create(string path, IFilePublication publication) => new(path, create: true, publication);

    /// <summary>Open an existing independently protected anchor. Never creates a missing file.</summary>
    public static FileRecordRollbackAnchor Open(string path) => Open(path, PlatformFilePublication.Instance);
    public static FileRecordRollbackAnchor Open(string path, IFilePublication publication) => new(path, create: false, publication);

    public void ValidateStorageRoot(string storageRoot)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(storageRoot), _path);
        if (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("The rollback anchor must be outside the database tree.");
        // A new repository may not exist yet. Check every existing ancestor
        // without creating it or accepting a link as a different storage root.
        var path = Path.GetFullPath(storageRoot);
        while (true)
        {
            try { _ = File.GetAttributes(path); break; }
            catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                var parent = Path.GetDirectoryName(path);
                if (parent is null) throw;
                path = parent;
            }
        }
        using var existing = TransferTree.Source(path);
        existing.VerifyLocation();
    }

    public void Verify(RecordFingerprint current) =>
        VerifyAsync(current).AsTask().GetAwaiter().GetResult();

    public ValueTask VerifyAsync(RecordFingerprint current, CancellationToken cancellationToken = default) =>
        VerifyCoreAsync(current, null, cancellationToken);

    public ValueTask VerifyManyAsync(IReadOnlyList<RecordFingerprint> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        cancellationToken.ThrowIfCancellationRequested();
        return records.Count == 0 ? ValueTask.CompletedTask : VerifyCoreAsync(default, records, cancellationToken);
    }

    private async ValueTask VerifyCoreAsync(RecordFingerprint single, IReadOnlyList<RecordFingerprint>? records,
        CancellationToken token)
    {
        // Give a local waiting writer a chance to acquire its exclusive file
        // lease even if new reads keep arriving. Readers do not queue behind one another.
        if (_writer.CurrentCount == 0)
        {
            await _writer.WaitAsync(token).ConfigureAwait(false);
            _writer.Release();
        }

        using var stream = await AcquireAsync(AnchorAccess.Verify, _file, token).ConfigureAwait(false);
        // The shared OS lease excludes commits in every process. Only replaying
        // externally appended frames needs exclusive access to our in-memory state.
        _state.EnterReadLock();
        try
        {
            if (stream.Length == _offset)
            {
                ValidatePrefix(stream);
                CheckRecords();
                return;
            }
        }
        finally { _state.ExitReadLock(); }

        _state.EnterWriteLock();
        try
        {
            Refresh(stream);
            CheckRecords();
        }
        finally { _state.ExitWriteLock(); }

        void CheckRecords()
        {
            token.ThrowIfCancellationRequested();
            if (records is null) Check(single);
            else
                for (var i = 0; i < records.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    Check(records[i]);
                }
        }
    }

    public void Commit(IReadOnlyList<RecordFingerprintChange> changes) =>
        CommitAsync(changes).AsTask().GetAwaiter().GetResult();

    public async ValueTask CommitAsync(IReadOnlyList<RecordFingerprintChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Count == 0) return;
        if (changes.Count > MaxEntriesPerFrame) throw new ArgumentOutOfRangeException(nameof(changes));
        await _writer.WaitAsync().ConfigureAwait(false);
        try
        {
            using var stream = await AcquireAsync(AnchorAccess.Commit, _file, default).ConfigureAwait(false);
            _state.EnterWriteLock();
            try { Append(stream, changes); }
            finally { _state.ExitWriteLock(); }
        }
        finally { _writer.Release(); }
    }

    private void Append(FileStream stream, IReadOnlyList<RecordFingerprintChange> changes)
    {
        Refresh(stream);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var frame = new byte[checked(sizeof(int) + changes.Count * EntrySize)];
        BinaryPrimitives.WriteInt32LittleEndian(frame, changes.Count);
        for (var i = 0; i < changes.Count; i++)
        {
            var change = changes[i];
            Check(change.Previous);
            if (!seen.Add(change.Previous.ContextDigest)) throw new InvalidDataException("Duplicate record in anchor commit.");
            var row = frame.AsSpan(sizeof(int) + i * EntrySize, EntrySize);
            Parse(change.Previous.ContextDigest).CopyTo(row);
            if (change.NewPayloadDigest is { } digest)
            {
                row[DigestBytes] = 1;
                Parse(digest).CopyTo(row[(DigestBytes + 1)..]);
            }
        }
        var next = Hash(frame);
        stream.Position = _offset;
        stream.Write(frame);
        stream.Write(next);
        stream.Flush();
        _publication.FlushFile(stream.SafeFileHandle);
        Apply(frame, next);
    }

    private void Check(RecordFingerprint fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint.ContextDigest);
        _heads.TryGetValue(fingerprint.ContextDigest, out var expected);
        if (expected != fingerprint.PayloadDigest) throw new RecordRollbackException();
    }

    private static byte[] Parse(string digest)
    {
        if (digest.Length != DigestBytes * 2 || !digest.All(char.IsAsciiHexDigitUpper))
            throw new InvalidDataException("An anchor fingerprint must be an uppercase SHA-256 digest.");
        return Convert.FromHexString(digest);
    }

    private async ValueTask<FileStream> AcquireAsync(AnchorAccess access, TransferIdentity? expected, CancellationToken token)
    {
        var deadline = Environment.TickCount64 + 5_000;
        var delay = 1;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using (var trusted = TransferTree.AnchorParent(_directory))
            {
                if (trusted.AnchorDirectory.Identity != _parent) throw new RecordRollbackException();
                var stream = trusted.TryOpenAnchor(_name, access, out var identity);
                if (stream is not null)
                {
                    if (!expected.HasValue || expected == identity) return stream;
                    stream.Dispose();
                    throw new RecordRollbackException();
                }
            }
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) throw new IOException("Timed out waiting for the rollback anchor.");
            await Task.Delay((int)Math.Min(delay, remaining), token).ConfigureAwait(false);
            delay = Math.Min(delay * 2, 32);
        }
    }

    private void ValidatePrefix(FileStream stream)
    {
        Span<byte> header = stackalloc byte[Magic.Length + DigestBytes];
        stream.ReadExactly(header);
        if (!header.StartsWith(Magic) || stream.Length < _offset)
            throw new InvalidDataException("Invalid or truncated rollback anchor.");
        if (_offset == 0)
        {
            _header = header.ToArray();
            _tail = SHA256.HashData(header);
            _offset = header.Length;
        }
        else if (!header.SequenceEqual(_header)) throw new RecordRollbackException();

        if (_offset > header.Length)
        {
            Span<byte> tail = stackalloc byte[DigestBytes];
            stream.Position = _offset - DigestBytes;
            stream.ReadExactly(tail);
            if (!CryptographicOperations.FixedTimeEquals(_tail, tail))
                throw new InvalidDataException("The last trusted rollback anchor transaction has changed.");
        }
    }

    private void Refresh(FileStream stream)
    {
        ValidatePrefix(stream);
        // Never accept a partially published transaction. Recovery requires the
        // independent trusted copy, never truncation or learning from the store.
        stream.Position = _offset;
        Span<byte> size = stackalloc byte[sizeof(int)];
        while (_offset < stream.Length)
        {
            stream.ReadExactly(size);
            var count = BinaryPrimitives.ReadInt32LittleEndian(size);
            if (count is < 1 or > MaxEntriesPerFrame || stream.Length - stream.Position < count * EntrySize + DigestBytes)
                throw new InvalidDataException("Incomplete or invalid anchor transaction.");
            var frame = new byte[sizeof(int) + count * EntrySize];
            size.CopyTo(frame);
            stream.ReadExactly(frame.AsSpan(sizeof(int)));
            var digest = new byte[DigestBytes];
            stream.ReadExactly(digest);
            if (!CryptographicOperations.FixedTimeEquals(digest, Hash(frame)))
                throw new InvalidDataException("Rollback anchor integrity check failed.");
            Apply(frame, digest);
        }
    }

    private byte[] Hash(byte[] frame)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(_tail);
        hash.AppendData(frame);
        return hash.GetHashAndReset();
    }

    private void Apply(byte[] frame, byte[] digest)
    {
        for (var offset = sizeof(int); offset < frame.Length; offset += EntrySize)
        {
            var row = frame.AsSpan(offset, EntrySize);
            var key = Convert.ToHexString(row[..DigestBytes]);
            if (row[DigestBytes] == 0) _heads.Remove(key);
            else _heads[key] = Convert.ToHexString(row[(DigestBytes + 1)..]);
        }
        _tail = digest;
        _offset += frame.Length + digest.Length;
    }
}
