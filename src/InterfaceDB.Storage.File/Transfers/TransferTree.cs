// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using static InterfaceDB.Engine.Storage.Files.Transfers.TransferFileSystem;

namespace InterfaceDB.Engine.Storage.Files.Transfers;

/// <summary>Scopes the pinned ancestor chain and tracks file identities across validation and copy.</summary>
internal sealed class TransferTree : IDisposable
{
    private readonly ITransferFileSystem _fileSystem;
    private readonly List<TransferDirectory> _chain = [];
    private readonly Dictionary<string, TransferIdentity> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TransferIdentity> _directories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Length, byte[] Sha256)> _expected = new(StringComparer.Ordinal);
    private readonly string? _destination;
    private bool _published;
    private bool _disposed;
    private TransferDirectory Root => _chain[^1];
    internal long AvailableBytes => OperatingSystem.IsWindows()
        ? WindowsTransferFileSystem.AvailableBytes(Root.AccessPath)
        : new DriveInfo(Root.AccessPath).AvailableFreeSpace;

    public static TransferTree Source(string path) => new(Current, path, null);

    internal static TransferTree AnchorParent(string path) => new(Current, path, null, anchorParent: true);

    public static TransferTree Stage(string path, string operation) => new(Current, path, operation);

    internal TransferTree(ITransferFileSystem fileSystem, string path, string? operation, bool anchorParent = false)
    {
        _fileSystem = fileSystem;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = full;
        if (operation is not null)
        {
            parent = Path.GetDirectoryName(full) ?? throw new IOException("Destination requires a parent directory.");
            _destination = Component(Path.GetFileName(full));
            Component(operation);
        }

        var volume = Path.GetPathRoot(parent) ?? throw InvalidEntry(parent);
        try
        {
            _chain.Add(fileSystem.OpenDirectory(null, volume, false, false));
            var parts = parent[volume.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            if (anchorParent && parts.Length > 0 && fileSystem is IAnchorFileSystem native)
            {
                foreach (var part in parts) Component(part);
                if (native.OpenAnchorParent(Root, parts) is { } pinned)
                {
                    _chain.Add(pinned);
                    return;
                }
            }
            foreach (var part in parts)
                _chain.Add(fileSystem.OpenDirectory(Root, part, create: operation is not null, exclusive: false));
            if (operation is null) return;
            var target = Path.Combine(Root.AccessPath, _destination!);
            if (Directory.Exists(target) || File.Exists(target))
                throw new IOException($"Destination '{full}' already exists. Overwrite is forbidden.");
            // Rename from inside an operation-private container. Renaming a public
            // staging name cannot select a different tree for publication.
            var name = $".{_destination}.{operation}-{Guid.NewGuid():N}";
            var container = fileSystem.OpenDirectory(Root, name, create: true, exclusive: true, privateContainer: true);
            try { _chain.Add(fileSystem.OpenDirectory(container, "store", create: true, exclusive: true)); }
            catch
            {
                TryCleanup(() => fileSystem.RemoveDirectory(Root, container));
                container.Dispose();
                throw;
            }
            _chain.Insert(_chain.Count - 1, container);
        }
        catch
        {
            foreach (var item in _chain) item.Dispose();
            throw;
        }
    }

    // The portable transfer adapter intentionally has no path-based fallback
    // for anchors. A witness must be opened relative to a pinned parent.
    internal TransferDirectory AnchorDirectory => _fileSystem is IAnchorFileSystem ? Root :
        throw new PlatformNotSupportedException(
            "The file rollback anchor requires native directory and file locking support. Configure a supported IRecordRollbackAnchor.");

    internal void RequireAnchorLocks()
    {
        // Use the actual native locking protocol on a private, exclusively
        // created probe. Never open the witness by path or use it for a probe.
        var name = ".idb-lock-probe-" + Guid.NewGuid().ToString("N");
        var owner = TryOpenAnchor(name, AnchorAccess.Create, out var identity)
            ?? throw new IOException("Unable to create an exclusive file locking probe.");
        try
        {
            using (owner)
            {
                using var reader = TryOpenAnchor(name, AnchorAccess.Verify, out _);
                using var writer = TryOpenAnchor(name, AnchorAccess.Commit, out _);
                if (reader is not null || writer is not null)
                    throw new NotSupportedException("This filesystem cannot enforce exclusive rollback anchor writes.");
            }
        }
        finally { _fileSystem.RemoveFile(Root, name, identity); }
    }

    internal FileStream? TryOpenAnchor(string name, AnchorAccess access, out TransferIdentity identity)
    {
        var parent = AnchorDirectory;
        var handle = ((IAnchorFileSystem)_fileSystem).TryOpenAnchor(parent, Component(name), access);
        identity = default;
        if (handle is null) return null;
        try
        {
            identity = _fileSystem.FileIdentity(handle);
            VerifyLocation();
            return new FileStream(handle, access == AnchorAccess.Verify ? FileAccess.Read : FileAccess.ReadWrite, 1);
        }
        catch { handle.Dispose(); throw; }
    }

    public void VerifyLocation()
    {
        for (var i = 0; i < _chain.Count; i++)
            _fileSystem.VerifyDirectory(i == 0 ? null : _chain[i - 1], _chain[i]);
    }

    public bool FileExists(string relative)
    {
        try { using var stream = OpenRead(relative); return true; }
        catch (FileNotFoundException) when (!_files.ContainsKey(relative)) { return false; }
    }

    public FileStream OpenRead(string relative) =>
        new(Open(relative, create: false, writeThrough: false), FileAccess.Read, 128 * 1024);

    public FileStream CreateFile(string relative, bool writeThrough = false) =>
        new(CreateHandle(relative, writeThrough), FileAccess.ReadWrite, 128 * 1024);

    public SafeFileHandle CreateHandle(string relative, bool writeThrough = true)
    {
        if (_destination is null) throw new InvalidOperationException("Transfer source is read-only.");
        return Open(relative, create: true, writeThrough);
    }

    private SafeFileHandle Open(string relative, bool create, bool writeThrough)
    {
        relative = Canonical(relative);
        var (directory, name) = Split(relative);
        using var scope = Walk(directory, create);
        var handle = _fileSystem.OpenFile(scope.Directory, name, create, writeThrough);
        try
        {
            var id = _fileSystem.FileIdentity(handle);
            if (_files.TryGetValue(relative, out var previous) && previous != id) throw InvalidEntry(relative);
            _files[relative] = id;
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    public void CreateDirectory(string relative)
    {
        if (_destination is null) throw new InvalidOperationException("Transfer source is read-only.");
        using var scope = Walk(Canonical(relative), create: true);
    }

    // Enumerate only names on the pinned directory. Re-open every selected entry
    // through the no-follow adapter, independently of enumeration metadata.
    public IEnumerable<(string Relative, bool IsDirectory)> Entries(string directory)
    {
        using var scope = Walk(directory, create: false);
        var info = new DirectoryInfo(scope.Directory.AccessPath);
        foreach (var item in info.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
        {
            var name = Component(item.Name);
            if ((item.Attributes & (FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
                throw InvalidEntry(name);
            yield return (directory.Length == 0 ? name : directory + "/" + name, item is DirectoryInfo);
        }
    }

    // Only the offline migration tool calls this, after closing a provider that
    // generated its own files beneath the operation's private working directory.
    // Backup and restore must always use their strict, predetermined inventories.
    internal void TrackPrivateWorkspaceForCleanup(string relative)
    {
        // Recovery may atomically replace a copied checkpoint. Never adopt
        // that replacement or let cleanup mask a provider result or failure.
        TryCleanup(() => TrackPrivateWorkspace(relative, seal: false, default));
    }

    internal void TrackPrivateWorkspace(string relative, bool seal, CancellationToken token)
    {
        if (_destination is null || _published || !_directories.ContainsKey(relative))
            throw new InvalidOperationException("The workspace must be an owned staging directory.");
        VerifyLocation();
        var buffer = seal ? new byte[128 * 1024] : null;
        Visit(relative, 0);

        void Visit(string path, int depth)
        {
            if (depth > 32) throw new InvalidDataException("Workspace is too deep.");
            foreach (var (entry, directory) in Entries(path))
            {
                token.ThrowIfCancellationRequested();
                if (directory) Visit(entry, depth + 1);
                else
                {
                    using var stream = OpenRead(entry);
                    if (buffer is not null)
                    {
                        var length = stream.Length;
                        ExpectContent(entry, length, ContentDigest(stream, length, buffer, token.ThrowIfCancellationRequested));
                    }
                }
            }
        }
    }

    // The source may be a live, growing log. Pin the exact admitted prefix of each
    // copied file and compare it after the verifier and the last directory flush.
    internal void ExpectContent(string relative, long length, byte[] sha256)
    {
        relative = Canonical(relative);
        if (_destination is null || !_files.ContainsKey(relative) || length < 0 ||
            sha256.Length != SHA256.HashSizeInBytes)
            throw new InvalidDataException("Invalid transfer digest.");
        _expected.Add(relative, (length, sha256));
    }

    private void VerifyContent(string relative, FileStream stream, byte[] buffer, Action checkBudget)
    {
        if (!_expected.TryGetValue(relative, out var expected)) return;
        if (stream.Length != expected.Length ||
            !CryptographicOperations.FixedTimeEquals(ContentDigest(stream, expected.Length, buffer, checkBudget), expected.Sha256))
            throw new InvalidDataException("A transferred file changed before publication.");
    }

    private static byte[] ContentDigest(FileStream stream, long length, byte[] buffer, Action checkBudget)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long remaining = length;
        while (remaining > 0)
        {
            checkBudget();
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read == 0) throw new InvalidDataException("A transfer file ended before its declared length.");
            hash.AppendData(buffer.AsSpan(0, read));
            remaining -= read;
        }
        if (stream.Length != length) throw new InvalidDataException("A transfer file changed length.");
        return hash.GetHashAndReset();
    }

    private void ValidateInventory(Action checkBudget, bool final = false)
    {
        VerifyLocation();
        var buffer = final && _expected.Count > 0 ? new byte[128 * 1024] : null;
        var count = 0;
        var directories = 0;
        Visit("");
        if (count != _files.Count || directories != _directories.Count)
            throw new InvalidDataException("An entry disappeared during the transfer.");

        void Visit(string path)
        {
            foreach (var (relative, directory) in Entries(path))
            {
                checkBudget();
                if (directory)
                {
                    if (!_directories.ContainsKey(relative)) throw InvalidEntry(relative);
                    directories++;
                    Visit(relative);
                    continue;
                }
                if (!_files.ContainsKey(relative))
                    throw InvalidEntry(relative);
                using var file = OpenRead(relative);
                if (buffer is not null) VerifyContent(relative, file, buffer, checkBudget);
                count++;
            }
        }
    }

    public string VerificationPath(CancellationToken cancellationToken)
    {
        ValidateInventory(cancellationToken.ThrowIfCancellationRequested);
        return Root.AccessPath;
    }

    public void Publish(Action<string> flushDirectory, CancellationToken cancellationToken, Action? checkBudget = null)
    {
        if (_destination is null || _published) throw new InvalidOperationException("No pending transfer.");
        void Check()
        {
            cancellationToken.ThrowIfCancellationRequested();
            checkBudget?.Invoke();
        }
        // Flush child entries before their parents. Recheck the entire inventory
        // after the last external callback and before the no-replace rename.
        foreach (var directory in _directories.Keys.OrderByDescending(item => item.Length))
        {
            Check();
            using var scope = Walk(directory, create: false);
            flushDirectory(scope.Directory.AccessPath);
        }
        flushDirectory(Root.AccessPath);
        ValidateInventory(Check, final: true);
        var container = _chain[^2];
        var parent = _chain[^3];
        if (Directory.EnumerateFileSystemEntries(container.AccessPath).Any(path => Path.GetFileName(path) != "store"))
            throw new InvalidDataException("Unexpected entry in the transfer workspace.");
        Check();
        VerifyLocation();
        _fileSystem.Publish(container, Root, parent, _destination);
        _published = true;
        flushDirectory(parent.AccessPath);
        Root.Dispose();
        using var final = _fileSystem.OpenDirectory(parent, _destination, false, false);
        if (final.Identity != Root.Identity) throw InvalidEntry(_destination);
        for (int i = 0; i < _chain.Count - 2; i++)
            _fileSystem.VerifyDirectory(i == 0 ? null : _chain[i - 1], _chain[i]);
    }

    // Keep handles bounded even for a million-file inventory. On each traversal
    // compare the opened child to its identity from the previous pass.
    private DirectoryScope Walk(string directory, bool create)
    {
        var scope = new DirectoryScope(Root);
        try
        {
            if (directory.Length == 0) return scope;
            var path = "";
            foreach (var component in Canonical(directory).Split('/'))
            {
                path = path.Length == 0 ? component : path + "/" + component;
                var known = _directories.TryGetValue(path, out var expected);
                var child = _fileSystem.OpenDirectory(scope.Directory, component, create && !known, create && !known);
                scope.Add(child);
                if (known && child.Identity != expected) throw InvalidEntry(path);
                if (!known) _directories.Add(path, child.Identity);
            }
            return scope;
        }
        catch { scope.Dispose(); throw; }
    }

    private static string Canonical(string path)
    {
        if (Path.IsPathRooted(path)) throw InvalidEntry(path);
        var relative = path.Replace(Path.DirectorySeparatorChar, '/');
        foreach (var name in relative.Split('/')) Component(name);
        return relative;
    }

    private static (string Directory, string Name) Split(string path)
    {
        var index = path.LastIndexOf('/');
        return index < 0 ? ("", path) : (path[..index], path[(index + 1)..]);
    }

    private sealed class DirectoryScope(TransferDirectory root) : IDisposable
    {
        private readonly List<TransferDirectory> _held = [];
        public TransferDirectory Directory => _held.Count == 0 ? root : _held[^1];
        public void Add(TransferDirectory directory) => _held.Add(directory);
        public void Dispose()
        {
            for (var i = _held.Count - 1; i >= 0; i--) _held[i].Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_destination is null) return;
            var container = _chain[^2];
            if (!_published)
            {
                foreach (var (path, identity) in _files)
                    TryCleanup(() =>
                    {
                        var (directory, name) = Split(path);
                        using var parent = Walk(directory, false);
                        _fileSystem.RemoveFile(parent.Directory, name, identity);
                    });
                foreach (var (path, identity) in _directories.OrderByDescending(item => item.Key.Length))
                    TryCleanup(() =>
                    {
                        var (directory, name) = Split(path);
                        using var parent = Walk(directory, false);
                        using var child = _fileSystem.OpenDirectory(parent.Directory, name, false, false);
                        if (child.Identity == identity) _fileSystem.RemoveDirectory(parent.Directory, child);
                    });
                TryCleanup(() => _fileSystem.RemoveDirectory(container, Root));
            }
            Root.Dispose();
            TryCleanup(() => _fileSystem.RemoveDirectory(_chain[^3], container));
        }
        finally
        {
            for (var i = _chain.Count - 1; i >= 0; i--) _chain[i].Dispose();
        }
    }

    private static void TryCleanup(Action cleanup)
    {
        try { cleanup(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Leave unverified entries for manual inspection. Never recursively delete a path.
        }
    }
}
