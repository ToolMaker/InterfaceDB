// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.IO.Enumeration;

namespace InterfaceDB.Engine.Storage.Files;

internal interface IReadyFileDirectory
{
    IEnumerable<string> Enumerate(string directory);
}

internal sealed class ReadyFileDirectory : IReadyFileDirectory
{
    internal static readonly ReadyFileDirectory Instance = new();

    // On Unix a glob still visits every directory entry. Discard ordinary file
    // names before converting to full paths or running a per-key pattern.
    public IEnumerable<string> Enumerate(string directory)
        => new FileSystemEnumerable<string>(directory, static (ref FileSystemEntry entry) => entry.ToFullPath(),
            new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false })
        {
            ShouldIncludePredicate = static (ref FileSystemEntry entry) =>
                entry.FileName.EndsWith(".ready", StringComparison.Ordinal) && !entry.IsDirectory
        };
}

/// <summary>
/// Called only after acquiring the corresponding record guard. The first request
/// scans immediately. Requests arriving during that scan can share the NEXT scan,
/// which starts after all their locks were acquired. No negative result survives
/// a call and no lock acquisition or commit runs under the directory gate.
/// </summary>
internal sealed class GuardedFileProposals(IReadyFileDirectory files)
{
    internal const string Marker = ".pending.";
    internal const string Suffix = ".ready";
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<Lookup>?> _waiting = new(StringComparer.Ordinal);

    private sealed class Lookup(string mask)
    {
        internal readonly TaskCompletionSource<string[]> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private List<string>? _matches;

        internal void Consider(string name, string path)
        {
            if (FileSystemName.MatchesWin32Expression(mask, name, ignoreCase: false))
                (_matches ??= []).Add(path);
        }

        internal string[] Complete() => Sorted(_matches);
    }

    private static string[] Sorted(List<string>? matches)
    {
        if (matches is null) return [];
        matches.Sort(StringComparer.Ordinal); // All paths share exactly the same directory.
        return matches.ToArray();
    }

    internal ValueTask<string[]> FindAsync(string directory, string name)
    {
        var mask = FileSystemName.TranslateWin32Expression(name + Marker + "*" + Suffix);
        lock (_gate)
        {
            if (_waiting.TryGetValue(directory, out var next))
            {
                var lookup = new Lookup(mask);
                if (next is null) _waiting[directory] = next = [];
                next.Add(lookup);
                return new(lookup.Result.Task);
            }
            _waiting.Add(directory, null);
        }

        try
        {
            var started = StoragePhaseTrace.Start();
            List<string>? matches = null;
            foreach (var path in files.Enumerate(directory))
                if (FileSystemName.MatchesWin32Expression(mask, Path.GetFileName(path), ignoreCase: false))
                    (matches ??= []).Add(path);
            StoragePhaseTrace.Scanned(started, 1);
            return new(Sorted(matches));
        }
        finally { Advance(directory); }
    }

    private void Advance(string directory)
    {
        List<Lookup>? pending;
        lock (_gate)
        {
            pending = _waiting[directory];
            if (pending is null)
            {
                _waiting.Remove(directory);
                return;
            }
            // Late arrivals can never use the scan we are about to start.
            _waiting[directory] = null;
        }
        if (!ThreadPool.UnsafeQueueUserWorkItem(static state =>
                state.Owner.Run(state.Directory, state.Requests),
                (Owner: this, Directory: directory, Requests: pending), preferLocal: false))
            Run(directory, pending);
    }

    private void Run(string directory, List<Lookup> requests)
    {
        try
        {
            var started = StoragePhaseTrace.Start();
            foreach (var path in files.Enumerate(directory))
            {
                var name = Path.GetFileName(path);
                foreach (var request in requests) request.Consider(name, path);
            }
            StoragePhaseTrace.Scanned(started, requests.Count);
            foreach (var request in requests) request.Result.TrySetResult(request.Complete());
        }
        catch (Exception error)
        {
            foreach (var request in requests) request.Result.TrySetException(error);
        }
        finally { Advance(directory); }
    }
}
