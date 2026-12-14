using System.Buffers.Binary;
using System.Security.Cryptography;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Serialization;
using Idb.Libraries.Implementation.Maintenance.Transfers;

namespace Idb.Libraries.Implementation.Encryption;

/// <summary>
/// A local witness for a separately secured, durable directory. The directory must
/// never be writable or restorable by the principals able to replace database files.
/// Use a remote IRecordRollbackAnchor if these trust domains cannot be separated.
/// </summary>
public sealed class FileRecordRollbackAnchor : IRecordRollbackAnchor
{
    private static ReadOnlySpan<byte> Magic => "IDB-ANCHOR-01"u8;
    private const int DigestBytes = 32;
    private const int EntrySize = DigestBytes + 1 + DigestBytes;
    private const int MaxEntriesPerFrame = 1_000_000;
    private readonly string _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _heads = new(StringComparer.Ordinal);
    private byte[] _tail = [];
    private byte[] _header = [];
    private long _offset;
    private TransferIdentity? _file;

    private FileRecordRollbackAnchor(string path, bool create)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(_path) ?? throw new ArgumentException("A trusted directory is required.", nameof(path));
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException("Provision the independent trusted directory first.");
        TransferFileSystem.Component(Path.GetFileName(_path));
        using var trusted = TransferTree.Source(parent);
        PlatformFileLeaseValidation.Instance.RequireExclusiveHandles(parent);
        if (create)
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
                BufferSize = 1, Options = FileOptions.WriteThrough
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var file = new FileStream(_path, options);
            _file = TransferFileSystem.Current.FileIdentity(file.SafeFileHandle);
            file.Write(Magic);
            file.Write(RandomNumberGenerator.GetBytes(DigestBytes));
            file.Flush(flushToDisk: true);
            PlatformFilePublication.Instance.FlushDirectory(parent);
        }
        trusted.VerifyLocation();
        using var existing = Acquire();
        Refresh(existing);
    }

    /// <summary>Provision once. Never use this to handle a failed Open.</summary>
    public static FileRecordRollbackAnchor Create(string path) => new(path, create: true);

    /// <summary>Open an existing independently protected anchor. Never creates a missing file.</summary>
    public static FileRecordRollbackAnchor Open(string path) => new(path, create: false);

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

    public void Verify(RecordFingerprint current)
    {
        lock (_gate)
        {
            using var stream = Acquire();
            Refresh(stream);
            Check(current);
        }
    }

    public void Commit(IReadOnlyList<RecordFingerprintChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Count == 0) return;
        if (changes.Count > MaxEntriesPerFrame) throw new ArgumentOutOfRangeException(nameof(changes));
        lock (_gate)
        {
            using var stream = Acquire();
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
            stream.Flush(flushToDisk: true);
            Apply(frame, next);
        }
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

    private FileStream Acquire()
    {
        var deadline = Environment.TickCount64 + 5_000;
        while (true)
        {
            try
            {
                if ((File.GetAttributes(_path) & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) != 0)
                    throw new InvalidDataException("The rollback anchor must be an ordinary file.");
                var stream = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough);
                try
                {
                    var identity = TransferFileSystem.Current.FileIdentity(stream.SafeFileHandle);
                    if (_file.HasValue && _file != identity) throw new RecordRollbackException();
                    _file = identity;
                    return stream;
                }
                catch { stream.Dispose(); throw; }
            }
            catch (IOException e) when (Environment.TickCount64 < deadline && (OperatingSystem.IsWindows()
                ? (e.HResult & 0xffff) == 32 : e.HResult is 11 or 35)) { Thread.Sleep(5); }
        }
    }

    private void Refresh(FileStream stream)
    {
        var header = new byte[Magic.Length + DigestBytes];
        stream.ReadExactly(header);
        if (!header.AsSpan().StartsWith(Magic) || stream.Length < _offset)
            throw new InvalidDataException("Invalid or truncated rollback anchor.");
        if (_offset == 0)
        {
            _header = header;
            _tail = SHA256.HashData(header);
            _offset = header.Length;
        }
        else if (!header.AsSpan().SequenceEqual(_header)) throw new RecordRollbackException();

        if (_offset > header.Length)
        {
            Span<byte> tail = stackalloc byte[DigestBytes];
            stream.Position = _offset - DigestBytes;
            stream.ReadExactly(tail);
            if (!CryptographicOperations.FixedTimeEquals(_tail, tail))
                throw new InvalidDataException("The last trusted rollback anchor transaction has changed.");
        }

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
