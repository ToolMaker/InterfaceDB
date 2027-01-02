// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Security.Cryptography;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Files.Transfers;

namespace InterfaceDB.Engine.Storage.Atlas;

// Per-transfer state. Validate each entry and enforce the same byte, depth,
// time and disk-space limits for a restore as for a backup.
internal sealed class AtlasStoreTransfer(
    int maximumFiles,
    long maximumTotalBytes,
    long maximumFileBytes,
    int maximumDirectoryDepth,
    TimeSpan maximumDuration,
    TransferTree destination,
    bool requireFreeSpaceAdmission,
    long minimumFreeSpaceReserveBytes)
{
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private readonly long _availableDestinationBytes = requireFreeSpaceAdmission
        ? destination.AvailableBytes
        : long.MaxValue;
    public int Files { get; private set; }
    public long Bytes { get; private set; }

    private void CheckDirectory(string path, int depth)
    {
        CheckDuration();
        if (depth > maximumDirectoryDepth)
            throw new InvalidDataException($"AtlasCore transfer exceeds the {maximumDirectoryDepth}-level directory limit at '{path}'.");
    }

    private void AdmitFile(string relative, long length)
    {
        CheckDuration();
        if (length < 0 || length > maximumFileBytes)
            throw new InvalidDataException($"AtlasCore transfer file '{relative}' exceeds the configured file-byte limit.");
        var nextFiles = checked(Files + 1);
        var nextBytes = checked(Bytes + length);
        if (nextFiles > maximumFiles || nextBytes > maximumTotalBytes)
            throw new InvalidDataException("AtlasCore transfer exceeds its configured file-count or total-byte limit.");
        if (requireFreeSpaceAdmission
            && (_availableDestinationBytes < nextBytes
                || _availableDestinationBytes - nextBytes < minimumFreeSpaceReserveBytes))
            throw new IOException(
                $"AtlasCore transfer requires {nextBytes:N0} bytes plus a {minimumFreeSpaceReserveBytes:N0}-byte free-space reserve, but only {_availableDestinationBytes:N0} bytes are available.");
        Files = nextFiles;
        Bytes = nextBytes;
    }

    public void CheckDuration()
    {
        if (_stopwatch.Elapsed > maximumDuration)
            throw new TimeoutException("AtlasCore transfer exceeded its configured duration limit.");
    }

    internal Task CopyAsync(TransferTree source, IDurableFileSystem files, CancellationToken token)
        // Traversal is sequential. Reuse one private buffer across the entire
        // tree instead of allocating a large buffer for each file.
        => CopyStoreTreeAsync(source, "", 0, new byte[128 * 1024], files, token);

    private async Task CopyStoreTreeAsync(
        TransferTree source,
        string directory,
        int depth,
        byte[] buffer,
        IDurableFileSystem files,
        CancellationToken cancellationToken)
    {
        CheckDirectory(directory, depth);
        foreach (var (relative, isDirectory) in source.Entries(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckDuration();
            if (isDirectory)
            {
                if (relative == ".idb-history") continue;
                if (!IsAllowedStoreDirectory(relative))
                    throw new InvalidDataException($"AtlasCore transfer contains unrecognized directory '{relative}'.");
                destination.CreateDirectory(relative);
                await CopyStoreTreeAsync(source, relative, depth + 1, buffer, files, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            var name = Path.GetFileName(relative);
            if (string.Equals(name, "writer.lock", StringComparison.OrdinalIgnoreCase)
                || (depth == 0 && (name == ".idb-revision-clock.lock" || name.StartsWith(".idb-revision-clock.creating-", StringComparison.Ordinal)))
                || name.Contains(".tmp-", StringComparison.Ordinal)
                || name.Contains(".recycle-", StringComparison.Ordinal))
                continue;

            if (!IsAllowedStoreFile(relative))
                throw new InvalidDataException($"AtlasCore transfer contains unrecognized file '{relative}'.");
            await using var input = source.OpenRead(relative);
            var length = input.Length;
            AdmitFile(relative, length);
            await using var output = destination.CreateFile(relative, writeThrough: true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long copied = 0;
            while (copied < length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CheckDuration();
                var requested = (int)Math.Min(buffer.Length, length - copied);
                var read = await input.ReadAsync(buffer.AsMemory(0, requested), cancellationToken).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException($"AtlasCore transfer source '{relative}' ended unexpectedly.");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                hash.AppendData(buffer.AsSpan(0, read));
                copied += read;
            }
            if (input.ReadByte() != -1)
            {
                throw new IOException($"AtlasCore transfer source '{relative}' grew while it was copied.");
            }
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            files.FlushFile(output.SafeFileHandle);
            destination.ExpectContent(relative, length, hash.GetHashAndReset());
        }
    }

    private static bool IsAllowedStoreDirectory(string relative)
    {
        var parts = relative.Split('/');
        if (parts.Length == 1)
            return parts[0] is "transactions" or "group-sets" or "hybrid-placement" or "search-indexes";
        if (parts.Length == 2 && parts[0] == "group-sets" && parts[1] == "sets") return true;
        if (parts.Length >= 3 && parts[0] == "group-sets" && parts[1] == "sets"
            && IsNumberedName(parts[2], "set-", digits: 20, suffix: ""))
        {
            if (parts.Length == 3) return true;
            if (!IsNumberedName(parts[3], "bucket-", digits: 8, suffix: "")) return false;
            return parts.Length == 4
                || (parts.Length == 5 && parts[4] is "segments" or "checkpoints");
        }
        return false;
    }

    private static bool IsAllowedStoreFile(string relative)
    {
        if (relative is "storage-format.idbatlas" or ".idb-revision-clock") return true;
        var parts = relative.Split('/');
        if (parts.Length == 2 && parts[0] == "transactions" && parts[1] == "commits.idbatx") return true;
        if (parts.Length == 2 && parts[0] == "hybrid-placement")
            return IsNumberedName(parts[1], "map-", 20, ".idbmap");
        if (parts.Length == 2 && parts[0] == "group-sets")
            return IsNumberedName(parts[1], "set-", 20, ".a")
                || IsNumberedName(parts[1], "set-", 20, ".b")
                || IsNumberedName(parts[1], "set-", 20, ".commit");
        if (parts.Length == 2 && parts[0] == "search-indexes")
            return parts[1].StartsWith("catalog-", StringComparison.Ordinal)
                && parts[1].EndsWith(".idbsidx", StringComparison.Ordinal);
        if (parts.Length == 6 && parts[0] == "group-sets" && parts[1] == "sets"
            && IsNumberedName(parts[2], "set-", 20, "")
            && IsNumberedName(parts[3], "bucket-", 8, ""))
        {
            return parts[4] switch
            {
                "segments" => IsNumberedName(parts[5], "segment-", 20, ".idbag"),
                "checkpoints" => IsNumberedName(parts[5], "checkpoint-", 20, ".idbagi"),
                _ => false
            };
        }
        return false;
    }

    private static bool IsNumberedName(string value, string prefix, int digits, string suffix)
    {
        if (!value.StartsWith(prefix, StringComparison.Ordinal)
            || !value.EndsWith(suffix, StringComparison.Ordinal)
            || value.Length != prefix.Length + digits + suffix.Length)
            return false;
        var numeric = value.AsSpan(prefix.Length, digits);
        return numeric.IndexOfAnyExceptInRange('0', '9') < 0;
    }

    internal static void EnsureSeparateTrees(string source, string destination, string operation)
    {
        if (IsSameOrDescendant(source, destination) || IsSameOrDescendant(destination, source))
        {
            throw new InvalidOperationException(
                $"AtlasCore {operation} source and destination must be separate directory trees.");
        }
    }

    private static bool IsSameOrDescendant(string parent, string candidate)
    {
        var relative = Path.GetRelativePath(parent, candidate);
        return string.Equals(relative, ".", StringComparison.Ordinal)
               || (!relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                   && !string.Equals(relative, "..", StringComparison.Ordinal)
                   && !Path.IsPathRooted(relative));
    }
}
