// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;

namespace InterfaceDB.Engine.Storage.Files;

/// <summary>Durably reserves timestamp ranges before use, including across reopen/deletion/clock rollback.</summary>
internal sealed class FileRevisionClock(string root, Func<long, long> nextRevision,
    Action<string> ensureDirectory, Action<string, string> replace, Action<Microsoft.Win32.SafeHandles.SafeFileHandle> flush)
{
    private readonly object _gate = new();
    private long _next;
    private long _end;
    private bool _directoryReady;

    public long ReadRevisionFloor()
    {
        lock (_gate)
            return Math.Max(_end, ReadReservation(Path.Combine(root, ".idb-revision-clock")));
    }

    private static long ReadReservation(string path)
    {
        try
        {
            using var current = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> reservation = stackalloc byte[16];
            if (current.Length != reservation.Length)
                throw new InvalidDataException("Invalid revision clock; restore the store including its clock.");
            current.ReadExactly(reservation);
            var floor = BinaryPrimitives.ReadInt64LittleEndian(reservation);
            if (floor < 0 || BinaryPrimitives.ReadInt64LittleEndian(reservation[8..]) != ~floor)
                throw new InvalidDataException("Corrupt revision clock; restore the store including its clock.");
            return floor;
        }
        catch (FileNotFoundException) { return 0; }
        catch (DirectoryNotFoundException) { return 0; }
    }

    public long Next(long observed)
    {
        lock (_gate)
        {
            var next = Math.Max(checked(_next + 1), nextRevision(observed));
            if (next > _end)
            {
                if (!_directoryReady)
                {
                    ensureDirectory(root);
                    _directoryReady = true;
                }
                var path = Path.Combine(root, ".idb-revision-clock");
                // The stable lease survives replacement of the clock file and serializes
                // independent processes. Upgrade every writer before using this protocol.
                using var lease = AcquireLease(path + ".lock");
                Span<byte> reservation = stackalloc byte[16];
                next = Math.Max(next, checked(ReadReservation(path) + 1));
                var reservedEnd = checked(next + 1_048_575);
                BinaryPrimitives.WriteInt64LittleEndian(reservation, reservedEnd);
                BinaryPrimitives.WriteInt64LittleEndian(reservation[8..], ~reservedEnd);
                var staging = path + ".creating-" + Guid.NewGuid().ToString("N");
                try
                {
                    using (var prepared = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough))
                    {
                        prepared.Write(reservation);
                        prepared.Flush();
                        flush(prepared.SafeFileHandle);
                    }
                    // No revision from this range is issued before durable publication.
                    // A torn staging write leaves the last committed clock untouched.
                    replace(staging, path);
                    _end = reservedEnd;
                }
                finally { if (File.Exists(staging)) File.Delete(staging); }
            }
            return _next = next;
        }
    }

    private static FileStream AcquireLease(string path)
    {
        var deadline = Environment.TickCount64 + 30_000;
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None); }
            catch (IOException) when (Environment.TickCount64 < deadline) { Thread.Sleep(5); }
        }
    }
}
