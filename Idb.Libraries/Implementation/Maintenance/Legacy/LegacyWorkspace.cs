using System.Buffers.Binary;
using Idb.Libraries.Implementation.Maintenance.Transfers;
using Idb.Libraries.Implementation.Serialization;

namespace Idb.Libraries.Implementation.Maintenance;

/// <summary>Copy the selected version through pinned handles. Never run engine recovery on the original.</summary>
internal sealed class LegacyWorkspace : IDisposable
{
    private const string Clock = ".idb-revision-clock";
    private readonly TransferTree _tree;
    private readonly string _versionDirectory;
    private readonly string _clockDirectory;
    internal string WorkingPath { get; }

    internal LegacyWorkspace(string target, string? provider, string version)
    {
        _versionDirectory = provider is null ? version : provider + "/" + version;
        _clockDirectory = provider is null ? "" : _versionDirectory + "/";
        _tree = TransferTree.Stage(target, "offline");
        try
        {
            _tree.CreateDirectory(_versionDirectory);
            WorkingPath = Path.Combine(_tree.VerificationPath(default), _versionDirectory);
        }
        catch { _tree.Dispose(); throw; }
    }

    internal async Task<long> CopyVersionAsync(string sourceRoot, long maximumBytes, int maximumEntries,
        CancellationToken token)
    {
        _copying = true;
        using var source = TransferTree.Source(sourceRoot);
        var floor = ReadClock(source, _clockDirectory + Clock);
        var remaining = maximumBytes;
        await VisitAsync(_versionDirectory, 0).ConfigureAwait(false);
        source.VerifyLocation();
        _tree.VerifyLocation();
        _copying = false;
        return floor;

        async Task VisitAsync(string directory, int depth)
        {
            if (depth > 32) throw new InvalidDataException("Legacy store path is too deep.");
            foreach (var (entry, isDirectory) in source.Entries(directory))
            {
                token.ThrowIfCancellationRequested();
                if (--maximumEntries < 0) throw new InvalidDataException("Legacy copy entry limit exceeded.");
                var name = Path.GetFileName(entry);
                if (isDirectory)
                {
                    if (name == RetainedHistoryNamespace.DirectoryName)
                        throw new InvalidDataException("Close retained editing sessions before converting a private snapshot.");
                    _tree.CreateDirectory(entry);
                    await VisitAsync(entry, depth + 1).ConfigureAwait(false);
                    continue;
                }
                using var original = source.OpenRead(entry);
                var length = original.Length;
                if (length > remaining) throw new InvalidDataException("Legacy copy byte limit exceeded.");
                remaining -= length;
                using var output = _tree.CreateFile(entry);
                var buffer = new byte[(int)Math.Min(length, 128 * 1024)];
                for (long copied = 0; copied < length;)
                {
                    var n = (int)Math.Min(length - copied, buffer.Length);
                    await original.ReadExactlyAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
                    await output.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
                    copied += n;
                }
                if (original.Length != length) throw new IOException("The offline snapshot changed during copy.");
            }
        }
    }

    private static long ReadClock(TransferTree source, string relative)
    {
        if (!source.FileExists(relative)) return 0;
        using var file = source.OpenRead(relative);
        Span<byte> bytes = stackalloc byte[16];
        if (file.Length != bytes.Length) throw new InvalidDataException("Invalid source revision clock.");
        file.ReadExactly(bytes);
        var floor = BinaryPrimitives.ReadInt64LittleEndian(bytes);
        if (floor < 0 || BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]) != ~floor)
            throw new InvalidDataException("Invalid source revision clock.");
        return floor;
    }

    internal void Seal(long clockFloor, CancellationToken token)
    {
        if (clockFloor > 0)
        {
            Span<byte> clock = stackalloc byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(clock, clockFloor);
            BinaryPrimitives.WriteInt64LittleEndian(clock[8..], ~clockFloor);
            using var file = _tree.CreateFile(_clockDirectory + Clock, writeThrough: true);
            file.Write(clock);
            file.Flush(flushToDisk: true);
            // The File clock is outside the version directory, unlike the engine clocks.
            if (_clockDirectory.Length == 0)
                _tree.ExpectContent(Clock, clock.Length, System.Security.Cryptography.SHA256.HashData(clock));
        }
        // No external callback may add entries that cleanup will treat as ours.
        _tree.TrackPrivateWorkspace(_versionDirectory, seal: true, token);
        _sealed = true;
    }

    internal void Publish(CancellationToken token)
    {
        if (!_sealed) throw new InvalidOperationException("Verify the offline workspace before publication.");
        _tree.Publish(PlatformFilePublication.Instance.FlushDirectory, token);
    }

    private bool _copying;
    private bool _sealed;
    public void Dispose()
    {
        try
        {
            // Until the snapshot is handed to a provider we own only entries
            // explicitly created through the tree. Never adopt a conflicting entry.
            if (!_copying && !_sealed) _tree.TrackPrivateWorkspaceForCleanup(_versionDirectory);
        }
        finally { _tree.Dispose(); }
    }
}
