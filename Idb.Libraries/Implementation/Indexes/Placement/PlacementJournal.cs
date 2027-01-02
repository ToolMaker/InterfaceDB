// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using System.Text;
using InterfaceDB.Engine.Storage.Files;

namespace InterfaceDB.Engine.Indexes;

/// <summary>
/// One durable request to reconcile an entire placement. Never retain payloads or physical keys.
/// Call Begin before changing either store and pair it with End even on uncertain outcomes.
/// Only a verified refresh of the same generation may retire committed work.
/// </summary>
internal sealed class PlacementJournal : IDisposable
{
    private const string FileName = "placement.idbintent";
    private const byte Clean = 0x5A, Dirty = 0xA5;
    private const int StatusOffset = 8 + SHA256.HashSizeInBytes;
    private static long _nextReceipt;

    private readonly object _gate = new();
    private readonly FileStream _file;
    private long? _receipt;
    private int _active;
    private bool _needsRepair;
    // Keep the crash marker armed until a verified clean close. Live receipts can
    // then advance without a second disk flush on every write/search cycle.
    private bool _armed;
    private bool _failed, _disposed;

    private readonly IFilePublication _publication;

    internal PlacementJournal(string directory, string owner, IFilePublication? publication = null)
    {
        _publication = publication ?? PlatformFilePublication.Instance;
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Path.IsPathFullyQualified(directory))
            throw new ArgumentException("Provide an absolute placement journal directory.", nameof(directory));
        var root = new DirectoryInfo(directory);
        if (root.Parent is null) throw new ArgumentException("Use a dedicated journal directory.", nameof(directory));
        for (var folder = root; folder is not null; folder = folder.Parent)
            RejectLink(folder);
        _publication.EnsureDirectory(root.FullName);
        var marker = new FileInfo(Path.Combine(root.FullName, FileName));
        RejectLink(marker);

        var exists = marker.Exists;
        _file = new FileStream(marker.FullName, exists ? FileMode.Open : FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
        try
        {
            Span<byte> header = stackalloc byte[StatusOffset];
            "IDB-PI01"u8.CopyTo(header);
            SHA256.HashData(Encoding.UTF8.GetBytes(owner), header[8..]);
            if (!exists)
            {
                _file.Write(header);
                Persist(Clean);
                _file.Flush();
                _publication.FlushFile(_file.SafeFileHandle);
                _publication.FlushDirectory(root.FullName);
            }
            else
            {
                Span<byte> bytes = stackalloc byte[StatusOffset + 1];
                if (_file.Length != bytes.Length)
                    throw new InvalidDataException("Invalid placement journal length.");
                _file.ReadExactly(bytes);
                if (!header.SequenceEqual(bytes[..StatusOffset]))
                    throw new InvalidDataException("The placement journal belongs to another index or is damaged.");
                // A torn status write can only trigger extra reconciliation.
                _needsRepair = bytes[StatusOffset] != Clean;
                // A previous process could have exited between writing the marker and
                // flushing it. Require durability before allowing new work to coalesce.
                if (_needsRepair) Arm();
            }
        }
        catch
        {
            _file.Dispose();
            throw;
        }

        static void RejectLink(FileSystemInfo entry)
        {
            if (entry.LinkTarget is not null || entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A placement journal cannot use a linked path.");
        }
    }

    internal bool Pending
    {
        get { lock (_gate) return _failed || _needsRepair || _active != 0; }
    }

    internal void Begin()
    {
        lock (_gate)
        {
            EnsureAvailable();
            if (!_armed) Arm();
            _receipt = null;
            _active++;
        }
    }

    internal void End(bool needsRepair)
    {
        lock (_gate)
        {
            EnsureAvailable();
            if (_active == 0) throw new InvalidOperationException("No active placement change.");
            _needsRepair |= needsRepair;
            _active--;
        }
    }

    internal long? Capture()
    {
        lock (_gate)
        {
            EnsureAvailable();
            if (_active != 0) return null;
            return _receipt ??= Interlocked.Increment(ref _nextReceipt);
        }
    }

    internal bool Acknowledge(long stamp)
    {
        lock (_gate)
        {
            EnsureAvailable();
            if (_active != 0 || stamp != _receipt) return false;
            _needsRepair = false;
            return true;
        }
    }

    private void EnsureAvailable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_failed) throw new IOException("Reopen the placement journal after a failed write.");
    }

    private void Arm()
    {
        Persist(Dirty);
        _armed = true;
    }

    private void Persist(byte value)
    {
        try
        {
            _file.Position = StatusOffset;
            _file.WriteByte(value);
            // The first admission must reach disk before the source may change. A lost clean
            // acknowledgement merely causes a redundant verification after a power failure.
            if (value == Dirty)
            {
                _file.Flush();
                _publication.FlushFile(_file.SafeFileHandle);
            }
        }
        catch
        {
            _failed = true;
            throw;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_armed && !_failed && !_needsRepair && _active == 0) Persist(Clean);
            }
            finally { _file.Dispose(); }
        }
    }
}
