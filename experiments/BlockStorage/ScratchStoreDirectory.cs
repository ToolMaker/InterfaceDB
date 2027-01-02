// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Development.Experiments.BlockStorage.Comparison;

// Each fixture gets its own directory. Raw-file checks also enforce an exact inventory.
internal sealed class ScratchStoreDirectory : IDisposable
{
    private readonly DirectoryInfo _directory;
    private readonly string _parent;
    private readonly bool _typed;
    internal string FullName => _directory.FullName;
    internal long FileBytes => _directory.EnumerateFiles().Sum(file => file.Length);

    internal ScratchStoreDirectory(bool crash = false, bool typed = false)
    {
        _typed = typed;
        var location = OperatingSystem.IsWindows() ? @"C:\Temp" : Path.GetTempPath();
        _parent = Path.GetFullPath(Path.Combine(location, crash ? "InterfaceDB-BlocksCrash" : "InterfaceDB-BlocksBench"));
        if (Directory.CreateDirectory(_parent).LinkTarget is not null)
            throw new IOException("Unexpected fixture directory link.");
        _directory = Directory.CreateDirectory(Path.Combine(_parent, Guid.NewGuid().ToString("N")));
        if (_directory.LinkTarget is not null) throw new IOException("Unexpected scratch link.");
    }

    public void Dispose()
    {
        _directory.Refresh();
        if (_directory.Parent?.FullName != _parent || _directory.LinkTarget is not null || _directory.Parent.LinkTarget is not null
            || !Guid.TryParseExact(_directory.Name, "N", out _)) throw new IOException("Unexpected fixture cleanup path.");
        if (_typed)
        {
            RejectLinks(_directory);
            _directory.Delete(true);
            return;
        }
        foreach (var entry in _directory.EnumerateFileSystemInfos())
        {
            if (entry is not FileInfo file || file.LinkTarget is not null ||
                file.Name is not ("records.idbblocks" or "blocks.lock" or "records.idbtree" or "tree.lock"))
                throw new IOException("Unexpected fixture artifact.");
            file.Delete();
        }
        _directory.Delete();
    }

    private static void RejectLinks(DirectoryInfo directory)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Unexpected benchmark link.");
            if (entry is DirectoryInfo child) RejectLinks(child);
        }
    }
}
