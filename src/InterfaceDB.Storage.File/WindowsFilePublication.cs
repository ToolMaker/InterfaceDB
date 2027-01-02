// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace InterfaceDB.Engine.Storage.Files;

internal static class WindowsFilePublication
{
    private const uint WriteThrough = 0x8;
    private const uint ReplaceExisting = 0x1;
    private const int AccessDenied = 5;
    private const int SharingViolation = 32;

    // Entries live only for a refused replacement. Lookup on the uncontended read path
    // must not take a lock or allocate state per record. This is a scheduling hint, not
    // the writer lease. Windows still arbitrates open handles across processes.
    private static readonly ConcurrentDictionary<string, Task> Pending = new(StringComparer.OrdinalIgnoreCase);
    private static int _active;

    internal static Task? PendingReplacement(string path)
        => Volatile.Read(ref _active) != 0 && Pending.TryGetValue(Normalize(path), out var task) ? task : null;

    // The caller owns the staged file and serializes writers. A short-lived reader
    // can prevent replacement even when it opened the old file with delete sharing.
    // Only repeat a refused rename, never the write or its commit callback.
    internal static int Move(string source, string destination, bool replace, Action<int> wait)
    {
        var from = Normalize(source);
        var to = Normalize(destination);
        var flags = WriteThrough | (replace ? ReplaceExisting : 0u);
        if (MoveFileEx(from, to, flags)) return 0;
        var error = Marshal.GetLastPInvokeError();
        if (!replace || !CanRetry(error, from, to)) return error;

        // Let existing readers drain. New readers of only this path await the result.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Pending.TryAdd(to, done.Task)) return error;
        Interlocked.Increment(ref _active);
        try
        {
            for (var attempt = 0; attempt < 7; attempt++)
            {
                wait(1 << Math.Min(attempt, 4));
                if (MoveFileEx(from, to, flags)) return 0;
                error = Marshal.GetLastPInvokeError();
                if (!CanRetry(error, from, to)) break;
            }
            return error;
        }
        finally
        {
            Pending.TryRemove(to, out _);
            Interlocked.Decrement(ref _active);
            done.SetResult();
        }
    }

    private static bool CanRetry(int error, string source, string destination)
        => error is AccessDenied or SharingViolation && File.Exists(source) && File.Exists(destination);

    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full
            : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string source, string destination, uint flags);
}
