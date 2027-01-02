#:property PublishAot=false
#:project ../src/InterfaceDB.Storage.File/InterfaceDB.Storage.File.csproj
// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using InterfaceDB.Engine.Storage.Files;
using Microsoft.Win32.SafeHandles;

// Manual diagnostic. No database files, no startup calibration and no changes to policy.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length is < 1 or > 3)
    throw new ArgumentException("Supply an existing scratch directory, optional rounds and writes per round.");
var folder = Path.GetFullPath(args[0]);
if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
int rounds = args.Length > 1 ? int.Parse(args[1]) : 5;
int count = args.Length > 2 ? int.Parse(args[2]) : 64;
if (rounds is < 1 or > 50 || count is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(args));

var files = DurableFileSystem.Instance;
var format = DurableFileSystem.InspectVolume(folder);
var dataSync = OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? "fdatasync"
    : OperatingSystem.IsWindows() && format == InterfaceDB.Engine.Storage.StoreFileSystem.Ntfs ? "NtFlushBuffersFileEx (data sync)" : null;
Console.WriteLine("# File commit timings");
Console.WriteLine();
Console.WriteLine($"{RuntimeInformation.OSDescription} · {RuntimeInformation.ProcessArchitecture} · .NET {Environment.Version} · {format}");
Console.WriteLine();
Console.WriteLine($"Full flush uses the storage provider. Data sync uses {dataSync ?? "no candidate on this volume"}.");
Console.WriteLine("The write-through row measures a different request. Timings cannot qualify a volume for durability.");
var cases = Enum.GetValues<Mode>().Where(m => dataSync != null || !UsesData(m)).ToArray();
foreach (int bytes in new[] { 4 * 1024, 48 * 1024 })
{
    var samples = cases.ToDictionary(m => m, _ => new List<double>(rounds * count));
    var setup = cases.ToDictionary(m => m, _ => 0.0);
    var frame = new byte[bytes];
    new Random(3571).NextBytes(frame);
    for (int round = -1; round < rounds; ++round)
    {
        // Discard a warm-up. Reverse order on alternate rounds.
        foreach (Mode mode in (round & 1) == 0 ? cases : cases.Reverse())
        {
            var (startCost, latencies) = Measure(mode, frame);
            if (round < 0) continue;
            setup[mode] += startCost;
            samples[mode].AddRange(latencies);
        }
    }
    Console.WriteLine();
    Console.WriteLine($"## {bytes / 1024} KiB per write · {rounds} × {count}");
    Console.WriteLine();
    Console.WriteLine("| Method | Median ms | p95 ms | Mean setup ms | Mean ms including setup |");
    Console.WriteLine("| --- | ---: | ---: | ---: | ---: |");
    foreach (var (mode, values) in samples)
    {
        values.Sort();
        int n = values.Count;
        double median = (values[(n - 1) / 2] + values[n / 2]) / 2;
        double p95 = values[(int)Math.Ceiling(.95 * n) - 1];
        Console.WriteLine($"| {mode} | {median:F3} | {p95:F3} | {setup[mode] / rounds:F3} | {(setup[mode] + values.Sum()) / n:F3} |");
    }
}

(double, double[]) Measure(Mode mode, byte[] frame)
{
    var path = Path.Combine(folder, $"idb-commit-{Guid.NewGuid():N}.tmp");
    var latencies = new double[count];
    int size = count * frame.Length;
    byte[]? prepared = mode is Mode.PreparedFull or Mode.PreparedData ? new byte[Math.Min(size, 1024 * 1024)] : null;
    var options = FileOptions.RandomAccess | (mode == Mode.WriteThrough ? FileOptions.WriteThrough : 0);
    long start = Stopwatch.GetTimestamp();
    using var file = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, options,
        mode == Mode.ReservedData ? size : 0);
    try
    {
        if (mode == Mode.ReservedData) RandomAccess.SetLength(file, size);
        if (prepared != null)
            for (int offset = 0; offset < size; offset += prepared.Length)
                RandomAccess.Write(file, prepared.AsSpan(0, Math.Min(prepared.Length, size - offset)), offset);
        files.FlushFile(file);
        double initialization = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(frame, i);
            start = Stopwatch.GetTimestamp();
            RandomAccess.Write(file, frame, (long)i * frame.Length);
            if (UsesData(mode)) Trial.Sync(file);
            else if (mode != Mode.WriteThrough) files.FlushFile(file);
            latencies[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        // Check every offset outside the measured interval. This is a readback, not a power-cut test.
        var readback = new byte[frame.Length];
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(frame, i);
            int at = 0;
            while (at < frame.Length)
            {
                var got = RandomAccess.Read(file, readback.AsSpan(at), (long)i * frame.Length + at);
                if (got == 0) throw new EndOfStreamException();
                at += got;
            }
            if (!readback.AsSpan().SequenceEqual(frame)) throw new InvalidDataException("Readback mismatch.");
        }
        return (initialization, latencies);
    }
    finally
    {
        file.Dispose();
        File.Delete(path);
    }
}

static bool UsesData(Mode m) => m is Mode.AppendData or Mode.ReservedData or Mode.PreparedData;

enum Mode { AppendFull, AppendData, ReservedData, PreparedFull, PreparedData, WriteThrough }

// These experimental calls operate only on the disposable file above.
static class Trial
{
    public static void Sync(SafeFileHandle file)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint fileDataSyncOnly = 4;
            int status = NtFlushBuffersFileEx(file, fileDataSyncOnly, 0, 0, out _);
            if (status != 0) throw new IOException($"Data-only flush failed (NTSTATUS 0x{status:X8}).");
            return;
        }
        while (fdatasync(file) != 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error != 4) throw new IOException("fdatasync failed.", new Win32Exception(error));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Completion { public nint Status; public nuint Information; }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtFlushBuffersFileEx(SafeFileHandle file, uint flags, nint parameters, uint size,
        out Completion completion);

    [DllImport("libc", SetLastError = true)]
    private static extern int fdatasync(SafeFileHandle file);
}
